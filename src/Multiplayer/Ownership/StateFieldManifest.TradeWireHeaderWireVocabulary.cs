using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent exact shape and codec-role contract for the fixed GTRD v1
    /// header. Its five values frame an application session only; they do not
    /// prove that a trade, item mutation, or terminal decision is authorized.
    /// </summary>
    internal static class PlayerTradeWireProtocolVocabulary
    {
        private const BindingFlags DeclaredMembers = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const string Namespace = "GraveyardKeeperCoop.Multiplayer";
        private const string File = "Multiplayer/Gameplay/PlayerTradeWireCodec.cs";

        private static readonly Dictionary<string, Type> FieldTypes = new Dictionary<string, Type>(StringComparer.Ordinal)
        {
            ["Phase"] = typeof(byte),
            ["FromHost"] = typeof(bool),
            ["LobbyId"] = typeof(ulong),
            ["HostSteamId"] = typeof(ulong),
            ["Epoch"] = typeof(ulong)
        };

        private static readonly Dictionary<string, string> CaptureTokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Phase"] = "Phase = phase;",
            ["FromHost"] = "FromHost = fromHost;",
            ["LobbyId"] = "LobbyId = lobbyId;",
            ["HostSteamId"] = "HostSteamId = hostSteamId;",
            ["Epoch"] = "Epoch = epoch;"
        };

        private static readonly Dictionary<string, string> EncodeTokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Phase"] = "writer.Write(phase);",
            ["FromHost"] = "writer.Write(fromHost ? (byte)1 : (byte)0);",
            ["LobbyId"] = "writer.Write(lobbyId);",
            ["HostSteamId"] = "writer.Write(hostSteamId);",
            ["Epoch"] = "writer.Write(epoch);"
        };

        private static readonly Dictionary<string, string> DecodeTokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Phase"] = "byte phase = reader.ReadByte();",
            ["FromHost"] = "byte direction = reader.ReadByte();",
            ["LobbyId"] = "ulong lobbyId = reader.ReadUInt64();",
            ["HostSteamId"] = "ulong hostSteamId = reader.ReadUInt64();",
            ["Epoch"] = "ulong epoch = reader.ReadUInt64();"
        };

        private static readonly Type HeaderType = typeof(PlayerTradeWireProtocolVocabulary).Assembly.GetType(
            Namespace + ".PlayerTradeWireHeader", false);
        private static readonly bool RuntimeShapeMatches = ValidateRecordType(
            StateFieldManifest.PlayerTradeWireHeaderPayloadId, HeaderType).Length == 0;

        internal static bool IsPayload(string payloadId) => string.Equals(payloadId?.Trim(),
            StateFieldManifest.PlayerTradeWireHeaderPayloadId, StringComparison.OrdinalIgnoreCase);

        internal static bool IsExactLogicalField(string payloadId, string fieldName) =>
            IsPayload(payloadId) && FieldTypes.ContainsKey(fieldName ?? string.Empty);

        internal static bool EnsureAllCoverage() => RuntimeShapeMatches && HeaderType != null &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.PlayerTradeWireHeaderPayloadId, HeaderType);

        internal static string[] GetExpectedPhysicalFields(string payloadId)
        {
            if (!IsPayload(payloadId)) return Array.Empty<string>();
            var fields = new List<string>(FieldTypes.Count);
            foreach (string name in FieldTypes.Keys) fields.Add("<" + name + ">k__BackingField");
            fields.Sort(StringComparer.Ordinal);
            return fields.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateManifest(string payloadId, IList<StateFieldRule> rules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (!IsPayload(payloadId)) return diagnostics.ToArray();
            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            if (rules != null)
                for (int i = 0; i < rules.Count; i++)
                {
                    StateFieldRule rule = rules[i];
                    if (rule == null || string.IsNullOrEmpty(rule.FieldName)) continue;
                    if (actual.ContainsKey(rule.FieldName))
                        diagnostics.Add(Diagnostic(payloadId, rule.FieldName, "header member is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }

            foreach (string name in FieldTypes.Keys)
            {
                if (!actual.TryGetValue(name, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, name, "the pinned GTRD header requires this field"));
                    continue;
                }
                bool roleSitesMatch = rule.CaptureFile == File && rule.CaptureToken == CaptureTokens[name] &&
                    rule.CodecFile == File && rule.CodecToken == EncodeTokens[name] &&
                    string.IsNullOrEmpty(rule.InstallToken) && string.IsNullOrEmpty(rule.InstallFile) &&
                    string.IsNullOrEmpty(rule.SerializationCondition);
                if (rule.Ownership != StateOwnershipKind.SessionRuntime || rule.Lane != StateFieldLane.Envelope ||
                    rule.Disposition != StateFieldDisposition.ConsumeAsFraming || !rule.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.PlayerTradeWireHeaderWireField || rule.AnchorName != name ||
                    !roleSitesMatch)
                    diagnostics.Add(Diagnostic(payloadId, name,
                        "owner, lane, disposition, serialized flag, capture/codec role sites or exact header-field anchor changed"));
                actual.Remove(name);
            }
            foreach (var unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key, "member is outside the pinned five-field GTRD header"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (!IsPayload(payloadId)) return diagnostics.ToArray();
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, string.Empty, "the GTRD header record type is unavailable"));
                return diagnostics.ToArray();
            }
            if (recordType.Name != "PlayerTradeWireHeader" || recordType.Namespace != Namespace ||
                !recordType.IsNotPublic || recordType.IsNested)
                diagnostics.Add(Diagnostic(payloadId, recordType.Name, "runtime type is not the pinned internal header"));
            if (recordType.BaseType != typeof(object) || !recordType.IsSealed)
                diagnostics.Add(Diagnostic(payloadId, recordType.Name, "header must be sealed with its complete shape declared directly"));

            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(DeclaredMembers))
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(Diagnostic(payloadId, property.Name, "header declares a duplicate property"));
                else properties.Add(property.Name, property);

            var fields = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            foreach (FieldInfo field in recordType.GetFields(DeclaredMembers))
                if (fields.ContainsKey(field.Name))
                    diagnostics.Add(Diagnostic(payloadId, field.Name, "header declares a duplicate field"));
                else fields.Add(field.Name, field);

            var expectedPhysical = new HashSet<string>(StringComparer.Ordinal);
            foreach (var expected in FieldTypes)
            {
                string name = expected.Key;
                string backingName = "<" + name + ">k__BackingField";
                expectedPhysical.Add(backingName);
                if (!properties.TryGetValue(name, out PropertyInfo property))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, name, "the exact logical header property is missing"));
                else if (property.PropertyType != expected.Value || property.GetIndexParameters().Length != 0 ||
                         property.GetMethod == null || !property.GetMethod.IsPublic || property.GetMethod.IsStatic ||
                         property.GetMethod.IsVirtual || property.SetMethod != null)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, name, "header property type or public getter-only shape changed"));

                if (!fields.TryGetValue(backingName, out FieldInfo backing))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, name, "the exact auto-property backing field is missing"));
                else if (!backing.IsPrivate || backing.IsStatic || !backing.IsInitOnly || backing.FieldType != expected.Value)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, name, "header backing field must remain private, readonly and exactly typed"));
            }
            foreach (var actual in properties)
                if (!FieldTypes.ContainsKey(actual.Key))
                    diagnostics.Add(Diagnostic(payloadId, actual.Key, "header has an unclassified logical property"));
            foreach (var actual in fields)
                if (!expectedPhysical.Contains(actual.Key))
                    diagnostics.Add(Diagnostic(payloadId, actual.Key, "header has an unclassified physical field"));

            ConstructorInfo[] constructors = recordType.GetConstructors(DeclaredMembers);
            Type[] expectedParameters = { typeof(byte), typeof(bool), typeof(ulong), typeof(ulong), typeof(ulong) };
            if (constructors.Length != 1 || constructors[0].IsStatic || !constructors[0].IsAssembly ||
                !ParametersMatch(constructors.Length == 1 ? constructors[0].GetParameters() : null, expectedParameters) ||
                recordType.TypeInitializer != null)
                diagnostics.Add(Diagnostic(payloadId, ".ctor", "the single internal constructor must remain (byte, bool, ulong, ulong, ulong)"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> readSource)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (readSource == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceFileMissing,
                    StateFieldManifest.PlayerTradeWireHeaderPayloadId, string.Empty, "no source reader was supplied"));
                return diagnostics.ToArray();
            }
            string source = readSource(File);
            if (source == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceFileMissing,
                    StateFieldManifest.PlayerTradeWireHeaderPayloadId, string.Empty, "the GTRD header source file is missing"));
                return diagnostics.ToArray();
            }
            CheckMethod(source, "internal PlayerTradeWireHeader(", CaptureTokens, "constructor capture", diagnostics);
            CheckMethod(source, "public static bool TryEncode(", EncodeTokens, "GTRD header writer", diagnostics);
            CheckMethod(source, "public static bool TryDecode(", DecodeTokens, "GTRD header reader", diagnostics);
            CheckToken(source, "public const int HeaderBytes = 31;", "HeaderBytes", "fixed GTRD header size", diagnostics);
            CheckToken(source, "public const int MaxFrameBytes = 2 * 1024 * 1024;", "MaxFrameBytes", "bounded complete frame", diagnostics);
            return diagnostics.ToArray();
        }

        private static void CheckMethod(string source, string marker, IDictionary<string, string> tokens,
            string role, List<StateFieldDiagnostic> diagnostics)
        {
            string body = MethodBody(source, marker);
            foreach (var pair in tokens)
                CheckToken(body, pair.Value, pair.Key, role, diagnostics);
        }

        private static string MethodBody(string source, string marker)
        {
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

        private static void CheckToken(string source, string token, string field, string role,
            List<StateFieldDiagnostic> diagnostics)
        {
            if (source.IndexOf(token, StringComparison.Ordinal) < 0)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceTokenMissing,
                    StateFieldManifest.PlayerTradeWireHeaderPayloadId, field,
                    "the " + role + " token '" + token + "' is absent from the pinned header source"));
        }

        private static bool ParametersMatch(ParameterInfo[] actual, Type[] expected)
        {
            if (actual == null || actual.Length != expected.Length) return false;
            for (int i = 0; i < actual.Length; i++)
                if (actual[i].ParameterType != expected[i]) return false;
            return true;
        }

        private static StateFieldDiagnostic Diagnostic(string payloadId, string fieldName, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch, payloadId, fieldName, message);
    }
}
