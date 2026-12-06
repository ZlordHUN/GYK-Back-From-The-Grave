using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent wire/CLR contract for the fixed trade readiness request and
    /// retained acknowledgement. These fields describe a consent exchange;
    /// they do not authorize settlement or item movement.
    /// </summary>
    internal static class PlayerTradeReadinessWireVocabulary
    {
        private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const string Namespace = "GraveyardKeeperCoop.Multiplayer";
        private const string StateFile = "Multiplayer/Gameplay/PlayerTradeReadyState.cs";
        private const string CodecFile = "Multiplayer/Gameplay/PlayerTradeReadinessCodec.cs";
        private const string GateFile = "Multiplayer/Gameplay/PlayerTradeReadinessGate.cs";
        private const string ManagerFile = "Multiplayer/Gameplay/PlayerTradeManager.cs";

        private static readonly Dictionary<string, Type> StateProperties = new Dictionary<string, Type>(StringComparer.Ordinal)
        {
            ["SessionId"] = typeof(ulong),
            ["StateVersion"] = typeof(ulong),
            ["RequestSequence"] = typeof(int),
            ["OwnRevision"] = typeof(int),
            ["PartnerRevision"] = typeof(int),
            ["OwnReady"] = typeof(bool),
            ["PartnerReady"] = typeof(bool)
        };

        private static readonly string[] StateNames =
        {
            "SessionId", "StateVersion", "RequestSequence", "OwnRevision",
            "PartnerRevision", "OwnReady", "PartnerReady"
        };

        private static readonly string[] RequestNames =
        {
            "SessionId", "Sequence", "OwnRevision", "PartnerRevision", "Ready"
        };

        private static readonly Dictionary<string, string> StateCapture = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SessionId"] = "SessionId = sessionId;",
            ["StateVersion"] = "StateVersion = stateVersion;",
            ["RequestSequence"] = "RequestSequence = requestSequence;",
            ["OwnRevision"] = "OwnRevision = ownRevision;",
            ["PartnerRevision"] = "PartnerRevision = partnerRevision;",
            ["OwnReady"] = "OwnReady = ownReady;",
            ["PartnerReady"] = "PartnerReady = partnerReady;"
        };

        private static readonly Dictionary<string, string> StateEncode = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SessionId"] = "writer.Write(state.SessionId);",
            ["StateVersion"] = "writer.Write(state.StateVersion);",
            ["RequestSequence"] = "writer.Write(state.RequestSequence);",
            ["OwnRevision"] = "writer.Write(state.OwnRevision);",
            ["PartnerRevision"] = "writer.Write(state.PartnerRevision);",
            ["OwnReady"] = "writer.Write(state.OwnReady ? (byte)1 : (byte)0);",
            ["PartnerReady"] = "writer.Write(state.PartnerReady ? (byte)1 : (byte)0);"
        };

        private static readonly Dictionary<string, string> StateDecode = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SessionId"] = "ulong sessionId = reader.ReadUInt64();",
            ["StateVersion"] = "ulong version = reader.ReadUInt64();",
            ["RequestSequence"] = "int sequence = reader.ReadInt32();",
            ["OwnRevision"] = "int ownRevision = reader.ReadInt32();",
            ["PartnerRevision"] = "int partnerRevision = reader.ReadInt32();",
            ["OwnReady"] = "byte ownReady = reader.ReadByte();",
            ["PartnerReady"] = "byte partnerReady = reader.ReadByte();"
        };

        private static readonly Dictionary<string, string> StateConsume = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["OwnReady"] = "IsReady = state.OwnReady;",
            ["PartnerReady"] = "PartnerReady = state.PartnerReady;"
        };

        private static readonly Dictionary<string, string> RequestCapture = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SessionId"] = "ulong requestedSession = localSessionId;",
            ["Sequence"] = "out int sequence)",
            ["OwnRevision"] = "int requestedOwnRevision = localRevision;",
            ["PartnerRevision"] = "int requestedPartnerRevision = remoteRevision;",
            ["Ready"] = "bool ready = requestedGate != null && !requestedGate.IsReady;"
        };

        private static readonly Dictionary<string, string> RequestEncode = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SessionId"] = "writer.Write(sessionId);",
            ["Sequence"] = "writer.Write(sequence);",
            ["OwnRevision"] = "writer.Write(ownRevision);",
            ["PartnerRevision"] = "writer.Write(partnerRevision);",
            ["Ready"] = "writer.Write(ready ? (byte)1 : (byte)0);"
        };

        private static readonly Dictionary<string, string> RequestDecode = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SessionId"] = "ulong candidateSession = reader.ReadUInt64();",
            ["Sequence"] = "int candidateSequence = reader.ReadInt32();",
            ["OwnRevision"] = "int candidateOwn = reader.ReadInt32();",
            ["PartnerRevision"] = "int candidatePartner = reader.ReadInt32();",
            ["Ready"] = "byte candidateReady = reader.ReadByte();"
        };

        private static readonly Type StateType = typeof(PlayerTradeReadinessWireVocabulary).Assembly.GetType(
            Namespace + ".PlayerTradeReadyState", false);
        private static readonly bool StateShapeMatches = ValidateRecordType(
            StateFieldManifest.PlayerTradeReadyStatePayloadId, StateType).Length == 0;

        internal static bool IsPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.PlayerTradeReadyStatePayloadId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(payloadId?.Trim(), StateFieldManifest.PlayerTradeReadyRequestPayloadId, StringComparison.OrdinalIgnoreCase);

        internal static bool IsStatePayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.PlayerTradeReadyStatePayloadId, StringComparison.OrdinalIgnoreCase);

        internal static bool IsRequestPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.PlayerTradeReadyRequestPayloadId, StringComparison.OrdinalIgnoreCase);

        internal static bool IsExactLogicalField(string payloadId, string fieldName)
        {
            if (string.Equals(payloadId?.Trim(), StateFieldManifest.PlayerTradeReadyStatePayloadId, StringComparison.OrdinalIgnoreCase))
                return StateProperties.ContainsKey(fieldName ?? string.Empty);
            if (string.Equals(payloadId?.Trim(), StateFieldManifest.PlayerTradeReadyRequestPayloadId, StringComparison.OrdinalIgnoreCase))
                return Array.IndexOf(RequestNames, fieldName) >= 0;
            return false;
        }

        internal static bool IsExactAdmittedConsentField(string payloadId, string fieldName) =>
            (string.Equals(payloadId?.Trim(), StateFieldManifest.PlayerTradeReadyStatePayloadId, StringComparison.OrdinalIgnoreCase) &&
             (fieldName == "OwnReady" || fieldName == "PartnerReady")) ||
            (string.Equals(payloadId?.Trim(), StateFieldManifest.PlayerTradeReadyRequestPayloadId, StringComparison.OrdinalIgnoreCase) &&
             fieldName == "Ready");

        internal static bool EnsureStateRecordCoverage() => StateShapeMatches && StateType != null &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.PlayerTradeReadyStatePayloadId, StateType);

        internal static bool EnsureRequestFieldCoverage() =>
            StateFieldManifest.Validate(StateFieldManifest.PlayerTradeReadyRequestPayloadId).Length == 0;

        internal static bool EnsureAllCoverage() => EnsureStateRecordCoverage() && EnsureRequestFieldCoverage();

        internal static string[] GetExpectedPhysicalFields(string payloadId)
        {
            if (!string.Equals(payloadId?.Trim(), StateFieldManifest.PlayerTradeReadyStatePayloadId, StringComparison.OrdinalIgnoreCase))
                return Array.Empty<string>();
            var fields = new List<string>(StateNames.Length);
            for (int i = 0; i < StateNames.Length; i++)
                fields.Add("<" + StateNames[i] + ">k__BackingField");
            fields.Sort(StringComparer.Ordinal);
            return fields.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateManifest(string payloadId, IList<StateFieldRule> rules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            bool state = string.Equals(payloadId, StateFieldManifest.PlayerTradeReadyStatePayloadId, StringComparison.OrdinalIgnoreCase);
            bool request = string.Equals(payloadId, StateFieldManifest.PlayerTradeReadyRequestPayloadId, StringComparison.OrdinalIgnoreCase);
            if (!state && !request) return diagnostics.ToArray();

            string[] names = state ? StateNames : RequestNames;
            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            if (rules != null)
                for (int i = 0; i < rules.Count; i++)
                {
                    StateFieldRule rule = rules[i];
                    if (rule == null || string.IsNullOrEmpty(rule.FieldName)) continue;
                    if (actual.ContainsKey(rule.FieldName))
                        diagnostics.Add(Diagnostic(payloadId, rule.FieldName, "readiness field is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }

            for (int i = 0; i < names.Length; i++)
            {
                string name = names[i];
                if (!actual.TryGetValue(name, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, name, "the pinned readiness wire shape requires this field"));
                    continue;
                }
                bool admitted = IsExactAdmittedConsentField(payloadId, name);
                string capture = state ? StateCapture[name] : RequestCapture[name];
                string codec = state ? StateEncode[name] : RequestEncode[name];
                string captureFile = state ? StateFile : ManagerFile;
                string install = state
                    ? (StateConsume.ContainsKey(name) ? StateConsume[name] : string.Empty)
                    : (name == "Ready" ? "trade.Readiness.TrySetReady(" : string.Empty);
                string installFile = state ? (admitted ? GateFile : string.Empty) : (admitted ? ManagerFile : string.Empty);
                bool roles = rule.CaptureToken == capture && rule.CaptureFile == captureFile &&
                    rule.CodecToken == codec && rule.CodecFile == CodecFile &&
                    rule.InstallToken == install && rule.InstallFile == installFile &&
                    rule.SerializationCondition == "Always";
                if (rule.Ownership != StateOwnershipKind.SessionRuntime ||
                    rule.Lane != (admitted ? StateFieldLane.AdmittedTradeReadiness : StateFieldLane.Envelope) ||
                    rule.Disposition != (admitted ? StateFieldDisposition.ConsumeAsAdmittedTradeReadiness : StateFieldDisposition.ConsumeAsFraming) ||
                    !rule.Serialized || rule.AnchorKind != StateFieldAnchor.PlayerTradeReadinessWireField ||
                    rule.AnchorName != name || !roles)
                    diagnostics.Add(Diagnostic(payloadId, name,
                        "readiness owner, lane, disposition, field anchor, serialization condition or role sites changed"));
                actual.Remove(name);
            }
            foreach (var unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key, "field is outside the pinned readiness wire shape"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (IsRequestPayload(payloadId))
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, string.Empty, "the scalar request layout has no reflected CLR record"));
                return diagnostics.ToArray();
            }
            if (!IsStatePayload(payloadId))
                return diagnostics.ToArray();
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, string.Empty, "the retained readiness state type is unavailable"));
                return diagnostics.ToArray();
            }
            if (recordType.Name != "PlayerTradeReadyState" || recordType.Namespace != Namespace ||
                !recordType.IsNotPublic || recordType.IsNested || recordType.BaseType != typeof(object) || !recordType.IsSealed)
                diagnostics.Add(Diagnostic(payloadId, recordType.Name, "runtime type is not the pinned internal readiness state"));

            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(Declared))
                if (properties.ContainsKey(property.Name)) diagnostics.Add(Diagnostic(payloadId, property.Name, "duplicate state property"));
                else properties.Add(property.Name, property);
            var fields = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            foreach (FieldInfo field in recordType.GetFields(Declared))
                if (fields.ContainsKey(field.Name)) diagnostics.Add(Diagnostic(payloadId, field.Name, "duplicate state field"));
                else fields.Add(field.Name, field);

            var expectedBacking = new HashSet<string>(StringComparer.Ordinal);
            foreach (var expected in StateProperties)
            {
                string name = expected.Key;
                string backing = "<" + name + ">k__BackingField";
                expectedBacking.Add(backing);
                if (!properties.TryGetValue(name, out PropertyInfo property))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, name, "exact state property is missing"));
                else if (property.PropertyType != expected.Value || property.GetIndexParameters().Length != 0 ||
                         property.GetMethod == null || !property.GetMethod.IsPublic || property.GetMethod.IsStatic ||
                         property.GetMethod.IsVirtual || property.SetMethod != null)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, name, "state property type or getter-only shape changed"));
                if (!fields.TryGetValue(backing, out FieldInfo physical))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, name, "exact auto-property backing field is missing"));
                else if (!physical.IsPrivate || physical.IsStatic || !physical.IsInitOnly || physical.FieldType != expected.Value)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, name, "state backing field must remain private, readonly and exactly typed"));
            }
            foreach (var property in properties)
                if (!StateProperties.ContainsKey(property.Key)) diagnostics.Add(Diagnostic(payloadId, property.Key, "unclassified state property"));
            foreach (var field in fields)
                if (!expectedBacking.Contains(field.Key)) diagnostics.Add(Diagnostic(payloadId, field.Key, "unclassified physical state field"));

            ConstructorInfo[] constructors = recordType.GetConstructors(Declared);
            Type[] parameters = { typeof(ulong), typeof(ulong), typeof(int), typeof(int), typeof(int), typeof(bool), typeof(bool) };
            if (constructors.Length != 1 || !constructors[0].IsPrivate ||
                !ParametersMatch(constructors.Length == 1 ? constructors[0].GetParameters() : null, parameters) ||
                recordType.TypeInitializer != null)
                diagnostics.Add(Diagnostic(payloadId, ".ctor", "the sole private constructor must retain the exact seven-field signature"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateSourceEvidence(string payloadId, Func<string, string> readSource)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (readSource == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceFileMissing, payloadId,
                    string.Empty, "no source reader was supplied"));
                return diagnostics.ToArray();
            }
            if (string.Equals(payloadId, StateFieldManifest.PlayerTradeReadyStatePayloadId, StringComparison.OrdinalIgnoreCase))
            {
                string state = readSource(StateFile);
                string codec = readSource(CodecFile);
                string gate = readSource(GateFile);
                CheckMethod(state, "private PlayerTradeReadyState(", StateCapture, payloadId, "state constructor", diagnostics);
                CheckMethod(codec, "public static bool TryEncodeState(", StateEncode, payloadId, "state encoder", diagnostics);
                CheckMethod(codec, "public static bool TryDecodeState(", StateDecode, payloadId, "state decoder", diagnostics);
                CheckMethod(gate, "private void ApplyState(", StateConsume, payloadId, "consent transition", diagnostics);
                Check(codec, "public const int StateBytes = 31;", payloadId, "fixed state frame size", diagnostics);
            }
            else if (string.Equals(payloadId, StateFieldManifest.PlayerTradeReadyRequestPayloadId, StringComparison.OrdinalIgnoreCase))
            {
                string manager = readSource(ManagerFile);
                string codec = readSource(CodecFile);
                CheckMethod(manager, "public void PatchFinishOffer(", RequestCapture, payloadId, "request capture", diagnostics);
                CheckMethod(manager, "public void PatchFinishOffer(",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["request tuple"] = "ready, requestedOwnRevision, requestedPartnerRevision, out int sequence)"
                    }, payloadId, "sequence reservation", diagnostics);
                CheckMethod(manager, "private void HostHandleReady(",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["Ready"] = "trade.Readiness.TrySetReady(" },
                    payloadId, "host consent consumer", diagnostics);
                CheckMethod(codec, "public static bool TryEncodeRequest(", RequestEncode, payloadId, "request encoder", diagnostics);
                CheckMethod(codec, "public static bool TryDecodeRequest(", RequestDecode, payloadId, "request decoder", diagnostics);
                Check(codec, "public const int RequestBytes = 22;", payloadId, "fixed request frame size", diagnostics);
            }
            return diagnostics.ToArray();
        }

        private static void CheckMethod(string source, string marker, IDictionary<string, string> tokens,
            string payload, string role, List<StateFieldDiagnostic> diagnostics)
        {
            string body = MethodBody(source, marker);
            foreach (var token in tokens)
                Check(body, token.Value, payload, role + " field " + token.Key, diagnostics);
        }

        private static string MethodBody(string source, string marker)
        {
            if (source == null) return null;
            int start = source.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0) return string.Empty;
            int open = source.IndexOf('{', start);
            if (open < 0) return string.Empty;
            int depth = 0;
            for (int i = open; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                else if (source[i] == '}' && --depth == 0) return source.Substring(start, i - start + 1);
            }
            return string.Empty;
        }

        private static void Check(string source, string token, string payload, string role, List<StateFieldDiagnostic> diagnostics)
        {
            if (source == null || source.IndexOf(token, StringComparison.Ordinal) < 0)
                diagnostics.Add(new StateFieldDiagnostic(source == null ? StateFieldDiagnosticCode.SourceFileMissing : StateFieldDiagnosticCode.SourceTokenMissing,
                    payload, string.Empty, "the " + role + " source token is unavailable"));
        }

        private static bool ParametersMatch(ParameterInfo[] actual, Type[] expected)
        {
            if (actual == null || actual.Length != expected.Length) return false;
            for (int i = 0; i < actual.Length; i++) if (actual[i].ParameterType != expected[i]) return false;
            return true;
        }

        private static StateFieldDiagnostic Diagnostic(string payload, string field, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch, payload, field, message);
    }
}
