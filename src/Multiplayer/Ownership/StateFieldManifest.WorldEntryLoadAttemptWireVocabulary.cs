using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent schema for the eight logical WorldEntryLoadAttempt values,
    /// their complete CLR storage shape, and their GameStart role sites. The
    /// values are session descriptor/framing, not campaign or character state.
    /// </summary>
    internal static class WorldEntryLoadAttemptWireProtocolVocabulary
    {
        private const BindingFlags DeclaredInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags DeclaredFields = DeclaredInstance | BindingFlags.Static;
        private const string AttemptFile = "Multiplayer/Session/WorldEntryLoadAttempt.cs";
        private const string CodecFile = "Multiplayer/Session/WorldEntryLoadCodec.cs";
        private const string TransportFile = "Network/Steam/SteamP2PManager.WorldEntry.cs";
        private const string RunningJoinFile = "Network/Steam/SteamP2PManager.RunningGameJoin.cs";
        private const string Payload = StateFieldManifest.WorldEntryLoadAttemptPayloadId;

        private sealed class FieldSpec
        {
            internal FieldSpec(Type type, string capture, string write, string read)
            {
                Type = type;
                Capture = capture;
                Write = write;
                Read = read;
            }

            internal Type Type { get; }
            internal string Capture { get; }
            internal string Write { get; }
            internal string Read { get; }
        }

        private static readonly Dictionary<string, FieldSpec> Fields = BuildFields();

        internal static bool IsPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), Payload, StringComparison.OrdinalIgnoreCase);

        internal static bool IsExactLogicalField(string payloadId, string fieldName) =>
            IsPayload(payloadId) && fieldName != null && Fields.ContainsKey(fieldName);

        internal static bool EnsureRecordTypeCoverage(Type recordType) =>
            StateFieldRecordGuard.EnsureCoverage(Payload, recordType);

        internal static string[] GetExpectedPhysicalFields()
        {
            var names = new List<string>();
            foreach (string property in Fields.Keys)
                if (!string.Equals(property, "Roster", StringComparison.Ordinal))
                    names.Add("<" + property + ">k__BackingField");
            names.Add("members");
            names.Add("roster");
            names.Add("StrictUtf8");
            names.Add("MaxRosterCount");
            names.Add("MaxSaveSlotNameLength");
            names.Add("MaxSaveSlotBytes");
            names.Sort(StringComparer.Ordinal);
            return names.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateManifest(string payloadId, IList<StateFieldRule> rules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (!IsPayload(payloadId)) return diagnostics.ToArray();

            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            if (rules != null)
            {
                for (int i = 0; i < rules.Count; i++)
                {
                    StateFieldRule rule = rules[i];
                    if (rule == null || string.IsNullOrEmpty(rule.FieldName)) continue;
                    if (actual.ContainsKey(rule.FieldName))
                        diagnostics.Add(Diagnostic(rule.FieldName, "the descriptor field is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }
            }

            foreach (var expected in Fields)
            {
                if (!actual.TryGetValue(expected.Key, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        Payload, expected.Key, "the exact initial-load descriptor member is required"));
                    continue;
                }
                bool matches = rule.Ownership == StateOwnershipKind.SessionRuntime &&
                    rule.Lane == StateFieldLane.Envelope &&
                    rule.Disposition == StateFieldDisposition.ConsumeAsFraming && rule.Serialized &&
                    rule.AnchorKind == StateFieldAnchor.WorldEntryLoadAttemptWireField &&
                    string.Equals(rule.AnchorName, expected.Key, StringComparison.Ordinal) &&
                    string.Equals(rule.CaptureToken, expected.Value.Capture, StringComparison.Ordinal) &&
                    string.Equals(rule.CodecToken, expected.Value.Write, StringComparison.Ordinal) &&
                    string.IsNullOrEmpty(rule.InstallToken) &&
                    string.Equals(rule.CaptureFile, AttemptFile, StringComparison.Ordinal) &&
                    string.Equals(rule.CodecFile, CodecFile, StringComparison.Ordinal) &&
                    string.IsNullOrEmpty(rule.InstallFile) &&
                    string.Equals(rule.SerializationCondition, "Always", StringComparison.Ordinal);
                if (!matches)
                    diagnostics.Add(Diagnostic(expected.Key,
                        "owner, session lane, framing disposition, codec/capture/retention role site or schema anchor differs"));
                actual.Remove(expected.Key);
            }
            foreach (var unexpected in actual)
                diagnostics.Add(Diagnostic(unexpected.Key, "field is outside the pinned initial-load descriptor"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (!IsPayload(payloadId)) return diagnostics.ToArray();
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    Payload, string.Empty, "the immutable initial-load descriptor type is unavailable"));
                return diagnostics.ToArray();
            }

            if (recordType.Name != "WorldEntryLoadAttempt" ||
                recordType.Namespace != "GraveyardKeeperCoop.Multiplayer" || !recordType.IsPublic ||
                !recordType.IsClass || !recordType.IsSealed || recordType.IsNested ||
                recordType.IsGenericType || recordType.IsAbstract || recordType.BaseType != typeof(object))
                diagnostics.Add(Diagnostic(recordType.Name, "runtime type is not the pinned public sealed descriptor"));

            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(DeclaredInstance))
            {
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(Diagnostic(property.Name, "descriptor has a duplicate or shadowed property"));
                else properties.Add(property.Name, property);
            }
            foreach (var expected in Fields)
            {
                if (!properties.TryGetValue(expected.Key, out PropertyInfo property))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        Payload, expected.Key, "the exact logical descriptor property is missing"));
                    continue;
                }
                if (property.DeclaringType != recordType || property.PropertyType != expected.Value.Type ||
                    property.GetIndexParameters().Length != 0 || property.GetMethod == null ||
                    !property.GetMethod.IsPublic || property.SetMethod != null)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        Payload, expected.Key, "descriptor properties must be exact direct-declared public getter-only properties"));
            }
            foreach (var unexpected in properties)
                if (!Fields.ContainsKey(unexpected.Key))
                    diagnostics.Add(Diagnostic(unexpected.Key, "descriptor acquired an unclassified logical property"));

            var expectedPhysical = new Dictionary<string, Tuple<Type, bool, bool, bool>>(StringComparer.Ordinal);
            foreach (var pair in Fields)
                if (!string.Equals(pair.Key, "Roster", StringComparison.Ordinal))
                    expectedPhysical.Add("<" + pair.Key + ">k__BackingField",
                        Tuple.Create(pair.Value.Type, false, true, false));
            expectedPhysical.Add("members", Tuple.Create(typeof(ulong[]), false, true, false));
            expectedPhysical.Add("roster", Tuple.Create(typeof(ReadOnlyCollection<ulong>), false, true, false));
            expectedPhysical.Add("StrictUtf8", Tuple.Create(typeof(UTF8Encoding), true, true, false));
            expectedPhysical.Add("MaxRosterCount", Tuple.Create(typeof(int), true, false, true));
            expectedPhysical.Add("MaxSaveSlotNameLength", Tuple.Create(typeof(int), true, false, true));
            expectedPhysical.Add("MaxSaveSlotBytes", Tuple.Create(typeof(int), true, false, true));

            var fields = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type current = recordType; current != null && current != typeof(object); current = current.BaseType)
            {
                foreach (FieldInfo field in current.GetFields(DeclaredFields))
                {
                    if (fields.ContainsKey(field.Name))
                        diagnostics.Add(Diagnostic(field.Name, "descriptor shadows or duplicates a physical field"));
                    else fields.Add(field.Name, field);
                }
            }
            foreach (var expected in expectedPhysical)
            {
                if (!fields.TryGetValue(expected.Key, out FieldInfo field))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        Payload, expected.Key, "the exact declared storage field is missing"));
                    continue;
                }
                bool isStatic = expected.Value.Item2;
                bool isReadonly = expected.Value.Item3;
                bool isConstant = expected.Value.Item4;
                bool flagsMatch = field.DeclaringType == recordType && field.IsPrivate == !isConstant &&
                    field.IsPublic == isConstant && field.IsStatic == isStatic &&
                    field.IsInitOnly == isReadonly && field.IsLiteral == isConstant &&
                    field.FieldType == expected.Value.Item1;
                if (!flagsMatch)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        Payload, expected.Key, "physical descriptor field visibility, mutability, ownership or exact CLR type changed"));
                if (isConstant && field.IsLiteral)
                {
                    int expectedValue = expected.Key == "MaxRosterCount" ? 4 :
                        expected.Key == "MaxSaveSlotNameLength" ? 128 : 512;
                    object rawValue = null;
                    bool readable = false;
                    try
                    {
                        rawValue = field.GetRawConstantValue();
                        readable = true;
                    }
                    catch (Exception) { }
                    if (!readable || !Equals(rawValue, expectedValue))
                        diagnostics.Add(Diagnostic(expected.Key, "bounded descriptor constant changed"));
                }
            }
            foreach (var actual in fields)
                if (!expectedPhysical.ContainsKey(actual.Key))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                        Payload, actual.Key, "descriptor acquired an unclassified physical field"));

            ConstructorInfo[] constructors = recordType.GetConstructors(BindingFlags.Instance |
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            Type[] expectedParameters = { typeof(ulong), typeof(ulong), typeof(ulong), typeof(ulong), typeof(ulong),
                typeof(bool), typeof(string), typeof(ulong[]) };
            if (constructors.Length != 1 || !constructors[0].IsPrivate ||
                !ParametersMatch(constructors[0].GetParameters(), expectedParameters) ||
                recordType.TypeInitializer == null || recordType.GetEvents(DeclaredInstance).Length != 0 ||
                recordType.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).Length != 0)
                diagnostics.Add(Diagnostic(".ctor", "descriptor must retain its single private eight-argument constructor and exact support shape"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> readSource)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (readSource == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceFileMissing,
                    Payload, string.Empty, "no source reader was supplied"));
                return diagnostics.ToArray();
            }
            string attempt = readSource(AttemptFile);
            string codec = readSource(CodecFile);
            string transport = readSource(TransportFile);
            string runningJoin = readSource(RunningJoinFile);
            foreach (var expected in Fields)
            {
                CheckMethod(attempt, "private WorldEntryLoadAttempt(", expected.Value.Capture,
                    expected.Key + " descriptor construction", diagnostics);
                string writeMethod = expected.Key == "LobbyId" || expected.Key == "HostSteamId" ||
                    expected.Key == "SessionEpoch" || expected.Key == "WorldGenerationId" || expected.Key == "LoadId"
                    ? "private static void WriteHeader(" : "public static byte[] WriteStart(";
                CheckMethod(codec, writeMethod, expected.Value.Write,
                    expected.Key + " v1 writer", diagnostics);
                string readMethod = expected.Key == "LobbyId" || expected.Key == "HostSteamId" ||
                    expected.Key == "SessionEpoch" || expected.Key == "WorldGenerationId" || expected.Key == "LoadId"
                    ? "private static bool TryReadHeader(" : "public static bool TryReadStart(";
                CheckMethod(codec, readMethod, expected.Value.Read,
                    expected.Key + " v1 reader", diagnostics);
            }
            CheckMethod(attempt, "internal static bool TryCreateDecoded(",
                "if (!EnsureRecordTypeCoverage() ||", "decoded/factory pre-enumeration schema gate", diagnostics);
            CheckMethod(attempt, "internal static bool TryCreateDecoded(",
                "if (!EnsureRecordTypeCoverage() || unique.Count == 0 ||",
                "decoded/factory post-enumeration schema gate", diagnostics);
            CheckMethod(codec, "public static byte[] WriteStart(",
                "if (attempt == null || !WorldEntryLoadAttempt.EnsureRecordTypeCoverage()) return null;",
                "GameStart writer schema gate", diagnostics);
            CheckMethod(codec, "public static bool TryReadStart(",
                "if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||",
                "GameStart reader schema gate", diagnostics);
            CheckMethod(transport, "public bool TryReserveWorldEntryLoad(",
                "if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||", "reservation pre-roster schema gate", diagnostics);
            CheckMethod(transport, "public bool TryReserveWorldEntryLoad(",
                "!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||", "reservation post-roster schema gate", diagnostics);
            CheckMethod(transport, "public bool BroadcastGameStart(",
                "if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||", "start dispatch pre-claim schema gate", diagnostics);
            CheckMethod(transport, "private void HandleGameStartMessage(",
                "!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||", "incoming start pre-consume schema gate", diagnostics);
            CheckMethod(transport, "private void HandleGameStartMessage(",
                "session?.Role != ActorOperationSessionRole.Client", "incoming client session role", diagnostics);
            CheckMethod(transport, "private void HandleGameStartMessage(",
                "senderID.m_SteamID != session.HostSteamId", "incoming authenticated host sender", diagnostics);
            CheckMethod(transport, "private void HandleGameStartMessage(",
                "IsWorldEntryAttemptRosterExactAtAdmission(attempt, session)", "incoming frozen exact roster proof", diagnostics);
            CheckMethod(transport, "private void HandleGameStartMessage(",
                "activeWorldEntryAttempt = attempt;", "incoming descriptor retention site", diagnostics);
            CheckMethod(runningJoin, "internal void HandleRunningGameJoinResponse(",
                "WorldEntryLoadAttempt.EnsureRecordTypeCoverage()", "running-join descriptor child gate", diagnostics);
            CheckMethod(transport, "private void DispatchGameStartReceived(",
                "if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() ||\n                    !IsCurrentWorldEntryAttempt(attempt)) return;",
                "per-subscriber continuation schema/session gate", diagnostics);
            CheckMethod(transport, "public bool IsCurrentWorldEntryAttempt(",
                "if (!WorldEntryLoadAttempt.EnsureRecordTypeCoverage() || attempt == null ||",
                "retained descriptor currentness schema gate", diagnostics);
            return diagnostics.ToArray();
        }

        private static Dictionary<string, FieldSpec> BuildFields()
        {
            return new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["LobbyId"] = new FieldSpec(typeof(ulong), "LobbyId = lobbyId;", "writer.Write(attempt.LobbyId);", "lobby = reader.ReadUInt64();"),
                ["HostSteamId"] = new FieldSpec(typeof(ulong), "HostSteamId = hostSteamId;", "writer.Write(attempt.HostSteamId);", "host = reader.ReadUInt64();"),
                ["SessionEpoch"] = new FieldSpec(typeof(ulong), "SessionEpoch = epoch;", "writer.Write(attempt.SessionEpoch);", "epoch = reader.ReadUInt64();"),
                ["WorldGenerationId"] = new FieldSpec(typeof(ulong), "WorldGenerationId = worldGenerationId;", "writer.Write(attempt.WorldGenerationId);", "generation = reader.ReadUInt64();"),
                ["LoadId"] = new FieldSpec(typeof(ulong), "LoadId = loadId;", "writer.Write(attempt.LoadId);", "load = reader.ReadUInt64();"),
                ["IsNewGame"] = new FieldSpec(typeof(bool), "IsNewGame = isNewGame;", "writer.Write((byte)(attempt.IsNewGame ? 1 : 0));", "byte kind = reader.ReadByte();"),
                ["SaveSlotName"] = new FieldSpec(typeof(string), "SaveSlotName = slot;", "StrictUtf8.GetBytes(attempt.SaveSlotName)", "string slot = StrictUtf8.GetString(encodedSlot);"),
                ["Roster"] = new FieldSpec(typeof(IReadOnlyList<ulong>), "roster = Array.AsReadOnly(members);", "writer.Write(attempt.Roster[i]);", "roster[i] = member;")
            };
        }

        private static bool ParametersMatch(ParameterInfo[] actual, Type[] expected)
        {
            if (actual == null || actual.Length != expected.Length) return false;
            for (int i = 0; i < actual.Length; i++)
                if (actual[i].ParameterType != expected[i]) return false;
            return true;
        }

        private static void CheckMethod(string source, string marker, string token,
            string role, List<StateFieldDiagnostic> diagnostics)
        {
            int methodStart = source == null ? -1 : source.IndexOf(marker, StringComparison.Ordinal);
            int open = methodStart < 0 ? -1 : source.IndexOf('{', methodStart);
            if (open < 0)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceFileMissing,
                    Payload, role, "production method is unavailable"));
                return;
            }
            int depth = 1;
            int end = open + 1;
            while (end < source.Length && depth > 0)
            {
                if (source[end] == '{') depth++;
                else if (source[end] == '}') depth--;
                end++;
            }
            string body = source.Substring(open, end - open);
            if (body.IndexOf(token, StringComparison.Ordinal) < 0)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceTokenMissing,
                    Payload, role, "the exact descriptor role token moved or changed"));
        }

        private static StateFieldDiagnostic Diagnostic(string field, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch, Payload, field, message);
    }
}
