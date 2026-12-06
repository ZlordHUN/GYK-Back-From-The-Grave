using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent shape and variant-source contract for the GZNV v1 message
    /// envelope and v2 event body. Scope claims remain framing; variant values
    /// remain operation inputs or read-only sender observations, never authority.
    /// </summary>
    internal static class ZoneNavWireProtocolVocabulary
    {
        private const BindingFlags DeclaredProperties = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags AllDeclaredFields = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const string Namespace = "GraveyardKeeperCoop.Multiplayer";
        private const string MessageFile = "Multiplayer/World/ZoneNavMessageCodec.cs";
        private const string EventFile = "Multiplayer/World/ZoneNavEventCodec.cs";
        private const string EventSinkFile = "Multiplayer/World/ZoneNavSync.Events.cs";
        private const string LocalZoneFile = "Multiplayer/World/ZoneNavSync.LocalGDZones.cs";
        private static readonly Assembly RecordAssembly = typeof(ZoneNavWireProtocolVocabulary).Assembly;
        private static readonly Type MessageType = RecordAssembly.GetType(Namespace + ".ZoneNavMessage", false);
        private static readonly Type EventType = RecordAssembly.GetType(Namespace + ".ZoneNavEvent", false);

        private sealed class FieldSpec
        {
            internal FieldSpec(string type, StateOwnershipKind owner, StateFieldLane lane,
                StateFieldDisposition disposition, bool serialized, string condition,
                string capture, string codec, string effect, string captureFile,
                string codecFile, string effectFile)
            {
                Type = type;
                Owner = owner;
                Lane = lane;
                Disposition = disposition;
                Serialized = serialized;
                Condition = condition;
                Capture = capture;
                Codec = codec;
                Effect = effect;
                CaptureFile = captureFile;
                CodecFile = codecFile;
                EffectFile = effectFile;
            }

            internal string Type { get; }
            internal StateOwnershipKind Owner { get; }
            internal StateFieldLane Lane { get; }
            internal StateFieldDisposition Disposition { get; }
            internal bool Serialized { get; }
            internal string Condition { get; }
            internal string Capture { get; }
            internal string Codec { get; }
            internal string Effect { get; }
            internal string CaptureFile { get; }
            internal string CodecFile { get; }
            internal string EffectFile { get; }
        }

        private sealed class SourceClaim
        {
            internal SourceClaim(string payload, string field, string file, string token)
            {
                Payload = payload;
                Field = field;
                File = file;
                Token = token;
            }
            internal string Payload { get; }
            internal string Field { get; }
            internal string File { get; }
            internal string Token { get; }
        }

        private static readonly Dictionary<string, FieldSpec> MessageFields = BuildMessageFields();
        private static readonly Dictionary<string, FieldSpec> EventFields = BuildEventFields();
        private static readonly Dictionary<string, string> MessagePhysical = BuildMessagePhysical();
        private static readonly Dictionary<string, string> EventPhysical = BuildEventPhysical();
        private static readonly SourceClaim[] SourceClaims = BuildSourceClaims();
        private static readonly bool MessageTypeMatches = ValidateRecordType(
            StateFieldManifest.ZoneNavMessagePayloadId, MessageType).Length == 0;
        private static readonly bool EventTypeMatches = ValidateRecordType(
            StateFieldManifest.ZoneNavEventPayloadId, EventType).Length == 0;

        internal static bool IsPayload(string payloadId) =>
            IsMessagePayload(payloadId) || IsEventPayload(payloadId);

        internal static bool IsExactLogicalField(string payloadId, string fieldName) =>
            FieldsFor(payloadId)?.ContainsKey(fieldName ?? string.Empty) == true;

        internal static bool IsExactOperationField(string payloadId, string fieldName) =>
            payloadId == StateFieldManifest.ZoneNavEventPayloadId &&
            (fieldName == "Id" || fieldName == "Enabled" || fieldName == "LockParam");

        internal static bool EnsureMessageCoverage() => MessageTypeMatches &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.ZoneNavMessagePayloadId, MessageType);

        internal static bool EnsureEventCoverage() => EventTypeMatches &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.ZoneNavEventPayloadId, EventType);

        internal static string[] GetExpectedPhysicalFields(string payloadId)
        {
            Dictionary<string, string> fields = PhysicalFor(payloadId);
            if (fields == null) return Array.Empty<string>();
            var names = new List<string>(fields.Keys);
            names.Sort(StringComparer.Ordinal);
            return names.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateManifest(string payloadId, IList<StateFieldRule> rules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            Dictionary<string, FieldSpec> expected = FieldsFor(payloadId);
            if (expected == null) return diagnostics.ToArray();
            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            if (rules != null)
                for (int i = 0; i < rules.Count; i++)
                {
                    StateFieldRule rule = rules[i];
                    if (rule == null || string.IsNullOrEmpty(rule.FieldName)) continue;
                    if (actual.ContainsKey(rule.FieldName))
                        diagnostics.Add(Diagnostic(payloadId, rule.FieldName, "ZoneNav member is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }

            foreach (KeyValuePair<string, FieldSpec> pair in expected)
            {
                if (!actual.TryGetValue(pair.Key, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, pair.Key, "the pinned ZoneNav record requires this exact logical member"));
                    continue;
                }

                FieldSpec spec = pair.Value;
                StateFieldAnchor expectedAnchor = IsMessagePayload(payloadId)
                    ? StateFieldAnchor.ZoneNavMessageWireField
                    : StateFieldAnchor.ZoneNavEventWireField;
                if (rule.Ownership != spec.Owner || rule.Lane != spec.Lane ||
                    rule.Disposition != spec.Disposition || rule.Serialized != spec.Serialized ||
                    rule.AnchorKind != expectedAnchor || rule.AnchorName != pair.Key ||
                    rule.CaptureToken != spec.Capture || rule.CodecToken != spec.Codec ||
                    rule.InstallToken != spec.Effect || rule.CaptureFile != spec.CaptureFile ||
                    rule.CodecFile != spec.CodecFile || rule.InstallFile != spec.EffectFile ||
                    rule.SerializationCondition != spec.Condition)
                    diagnostics.Add(Diagnostic(payloadId, pair.Key,
                        "owner, lane, disposition, conditional serialization or exact ZoneNav role sites differ from the pinned contract"));
                if ((rule.FieldName == "LockParam" &&
                     StateOwnershipPolicy.ClassifyPlayerGameResParameter("lock_tp_param").Ownership != StateOwnershipKind.SessionRuntime) ||
                    (rule.FieldName == "Enabled" &&
                     StateOwnershipPolicy.ClassifyPlayerGameResParameter("lock_tp").Ownership != StateOwnershipKind.SessionRuntime))
                    diagnostics.Add(Diagnostic(payloadId, pair.Key,
                        "native navigation teleport-lock parameters are no longer session-owned"));
                actual.Remove(pair.Key);
            }

            foreach (KeyValuePair<string, StateFieldRule> unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key,
                    "field is outside the exact ZoneNav record vocabulary"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> readSource)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (readSource == null)
            {
                diagnostics.Add(Diagnostic(StateFieldManifest.ZoneNavEventPayloadId, string.Empty,
                    "no source reader was supplied for ZoneNav variant evidence"));
                return diagnostics.ToArray();
            }
            var cache = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < SourceClaims.Length; i++)
            {
                SourceClaim claim = SourceClaims[i];
                if (!cache.TryGetValue(claim.File, out string source))
                {
                    source = readSource(claim.File);
                    cache.Add(claim.File, source);
                }
                if (string.IsNullOrEmpty(source))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceFileMissing,
                        claim.Payload, claim.Field, "ZoneNav role source is unavailable: " + claim.File));
                else if (source.IndexOf(claim.Token, StringComparison.Ordinal) < 0)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceTokenMissing,
                        claim.Payload, claim.Field, "pinned ZoneNav writer, reader, producer or variant consumer is missing: " + claim.Token));
            }
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            Dictionary<string, FieldSpec> logical = FieldsFor(payloadId);
            Dictionary<string, string> expectedFields = PhysicalFor(payloadId);
            if (logical == null || expectedFields == null) return diagnostics.ToArray();
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, string.Empty, "the exact ZoneNav wire-record type is unavailable"));
                return diagnostics.ToArray();
            }

            string expectedName = IsMessagePayload(payloadId) ? "ZoneNavMessage" : "ZoneNavEvent";
            if (recordType.Name != expectedName || recordType.Namespace != Namespace ||
                !recordType.IsNotPublic || !recordType.IsClass || !recordType.IsSealed ||
                recordType.BaseType != typeof(object) || recordType.IsNested)
                diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                    "record must be the exact internal sealed top-level class directly based on object"));

            var physical = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            foreach (FieldInfo field in recordType.GetFields(AllDeclaredFields))
                if (physical.ContainsKey(field.Name))
                    diagnostics.Add(Diagnostic(payloadId, field.Name, "record has duplicate physical fields"));
                else physical.Add(field.Name, field);

            foreach (KeyValuePair<string, string> expected in expectedFields)
            {
                if (!physical.TryGetValue(expected.Key, out FieldInfo field))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, expected.Key, "the pinned physical ZoneNav field is missing"));
                    continue;
                }
                Type expectedType = PhysicalType(recordType, expected.Value);
                if (field.IsStatic || !field.IsPrivate || !field.IsInitOnly || expectedType == null || field.FieldType != expectedType)
                    diagnostics.Add(Diagnostic(payloadId, expected.Key,
                        "physical field name, exact CLR type, private visibility or readonly shape changed"));
            }

            foreach (KeyValuePair<string, FieldInfo> field in physical)
                if (!expectedFields.ContainsKey(field.Key))
                    diagnostics.Add(Diagnostic(payloadId, field.Key, "record has an unclassified physical field"));

            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(DeclaredProperties))
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(Diagnostic(payloadId, property.Name, "record has duplicate logical properties"));
                else properties.Add(property.Name, property);

            foreach (KeyValuePair<string, FieldSpec> expected in logical)
            {
                if (IsMessagePayload(payloadId) && expected.Key == "payload") continue;
                if (!properties.TryGetValue(expected.Key, out PropertyInfo property))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, expected.Key, "the pinned public logical property is missing"));
                    continue;
                }
                Type expectedType = PhysicalType(recordType, expected.Value.Type);
                if (expectedType == null || property.PropertyType != expectedType ||
                    property.GetIndexParameters().Length != 0 || property.GetMethod == null ||
                    !property.GetMethod.IsPublic || property.GetMethod.IsStatic || property.SetMethod != null)
                    diagnostics.Add(Diagnostic(payloadId, expected.Key,
                        "logical property type or public getter-only shape changed"));
            }

            foreach (KeyValuePair<string, PropertyInfo> property in properties)
                if ((IsMessagePayload(payloadId) && property.Key == "payload") ||
                    !logical.ContainsKey(property.Key) || property.Value.GetMethod == null ||
                    property.Value.GetMethod.IsStatic ||
                    (property.Value.SetMethod != null && property.Value.SetMethod.IsStatic))
                    diagnostics.Add(Diagnostic(payloadId, property.Key, "record has an unclassified logical property"));

            int expectedPropertyCount = logical.Count - (IsMessagePayload(payloadId) ? 1 : 0);
            if (properties.Count != expectedPropertyCount)
                diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                    "record must expose exactly the pinned get-only logical property set"));

            Type[] parameters = IsMessagePayload(payloadId)
                ? new[] { typeof(ulong), typeof(ulong), typeof(ulong), typeof(ulong), typeof(uint), typeof(byte), typeof(byte[]) }
                : new[] { typeof(byte), typeof(uint), typeof(string), typeof(bool), typeof(int), typeof(byte), typeof(string) };
            ConstructorInfo[] constructors = recordType.GetConstructors(BindingFlags.Instance |
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            bool constructorMatches = constructors.Length == 1 && constructors[0].IsAssembly;
            if (constructorMatches)
            {
                ParameterInfo[] actual = constructors[0].GetParameters();
                constructorMatches = actual.Length == parameters.Length;
                for (int i = 0; constructorMatches && i < actual.Length; i++)
                    constructorMatches = actual[i].ParameterType == parameters[i];
            }
            if (!constructorMatches)
                diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                    "record must retain its one exact internal constructor signature"));
            return diagnostics.ToArray();
        }

        private static Dictionary<string, FieldSpec> BuildMessageFields()
        {
            return new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["LobbyId"] = MessageEnvelope("System.UInt64", "LobbyId = lobbyId;", "writer.Write(lobbyId);"),
                ["HostSteamId"] = MessageEnvelope("System.UInt64", "HostSteamId = hostId;", "writer.Write(hostId);"),
                ["Epoch"] = MessageEnvelope("System.UInt64", "Epoch = epoch;", "writer.Write(epoch);"),
                ["ActorSteamId"] = MessageEnvelope("System.UInt64", "ActorSteamId = actorId;", "writer.Write(actorId);"),
                ["Sequence"] = MessageDerived("System.UInt32", "Sequence = sequence;"),
                ["Subtype"] = MessageDerived("System.Byte", "Subtype = subtype;"),
                ["payload"] = MessageEnvelope("System.Byte[]", "payload = (byte[])body.Clone();", "writer.Write(frozen);")
            };
        }

        private static Dictionary<string, FieldSpec> BuildEventFields()
        {
            return new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["Subtype"] = EventFraming("System.Byte", "Always", "Subtype = subtype;", "writer.Write(subtype);"),
                ["Sequence"] = EventFraming("System.UInt32", "Always", "Sequence = sequence;", "writer.Write(sequence);"),
                ["Id"] = EventOperation("System.String", "Subtype != 4", "Id = id;",
                    "if (subtype != 4) WriteString(writer, encodedId);", "save.known_world_zones.Add(incoming.Id);"),
                ["Enabled"] = EventOperation("System.Boolean", "Subtype == 2 || Subtype == 3 || Subtype == 4 || Subtype == 6",
                    "Enabled = enabled;", "if (subtype == 2 || subtype == 3 || subtype == 4 || subtype == 6) writer.Write(enabled);",
                    "gameObject.SetActive(incoming.Enabled);"),
                ["LockParam"] = EventOperation("System.Int32", "Subtype == 4", "LockParam = lockParam;",
                    "if (subtype == 4) writer.Write(lockParam);",
                    "playerData.SetParam(\"lock_tp_param\", (float)incoming.LockParam);"),
                ["EventType"] = EventReadOnly("System.Byte", "EventType = eventType;",
                    "if (subtype == 5) { writer.Write(eventType); WriteString(writer, encodedMusic); }"),
                ["Music"] = EventReadOnly("System.String", "Music = music;",
                    "if (subtype == 5) { writer.Write(eventType); WriteString(writer, encodedMusic); }")
            };
        }

        private static Dictionary<string, string> BuildMessagePhysical()
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["payload"] = "System.Byte[]"
            };
            AddBackingFields(fields, MessageFields);
            return fields;
        }

        private static Dictionary<string, string> BuildEventPhysical()
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            AddBackingFields(fields, EventFields);
            return fields;
        }

        private static void AddBackingFields(Dictionary<string, string> physical,
            Dictionary<string, FieldSpec> logical)
        {
            foreach (KeyValuePair<string, FieldSpec> field in logical)
                if (!(field.Key == "payload" && field.Value.Type == "System.Byte[]"))
                    physical["<" + field.Key + ">k__BackingField"] = field.Value.Type;
        }

        private static SourceClaim[] BuildSourceClaims() => new[]
        {
            Claim(StateFieldManifest.ZoneNavMessagePayloadId, "LobbyId", MessageFile, "writer.Write(lobbyId);"),
            Claim(StateFieldManifest.ZoneNavMessagePayloadId, "HostSteamId", MessageFile, "writer.Write(hostId);"),
            Claim(StateFieldManifest.ZoneNavMessagePayloadId, "Epoch", MessageFile, "writer.Write(epoch);"),
            Claim(StateFieldManifest.ZoneNavMessagePayloadId, "ActorSteamId", MessageFile, "writer.Write(actorId);"),
            Claim(StateFieldManifest.ZoneNavMessagePayloadId, "payload", MessageFile, "writer.Write(frozen);"),
            Claim(StateFieldManifest.ZoneNavMessagePayloadId, "Sequence", MessageFile, "sequence = snapshot.Sequence;"),
            Claim(StateFieldManifest.ZoneNavMessagePayloadId, "Sequence", MessageFile, "sequence = navigationEvent.Sequence;"),
            Claim(StateFieldManifest.ZoneNavMessagePayloadId, "Subtype", MessageFile, "subtype = navigationEvent.Subtype;"),
            Claim(StateFieldManifest.ZoneNavMessagePayloadId, "Subtype", MessageFile, "if (body[1] == 0)"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "Subtype", EventFile, "writer.Write(subtype);"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "Sequence", EventFile, "writer.Write(sequence);"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "Id", EventFile, "if (subtype != 4) WriteString(writer, encodedId);"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "Id", EventFile, "string id = subtype == 4 ? null : ReadString(reader, subtype != 5 && subtype != 6), music = null;"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "Enabled", EventFile, "if (subtype == 2 || subtype == 3 || subtype == 4 || subtype == 6) writer.Write(enabled);"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "Enabled", EventFile,
                "if (subtype == 2 || subtype == 3 || subtype == 4 || subtype == 6)\n                    {\n                        byte value = reader.ReadByte();\n                        if (value > 1) return false;\n                        enabled = value == 1;\n                    }"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "LockParam", EventFile, "if (subtype == 4) writer.Write(lockParam);"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "LockParam", EventFile, "if (subtype == 4) lockParam = reader.ReadInt32();"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "EventType", EventFile, "if (subtype == 5) { writer.Write(eventType); WriteString(writer, encodedMusic); }"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "EventType", EventFile, "eventType = reader.ReadByte();"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "EventType", EventFile, "if (subtype == 6) writer.Write(eventType);"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "EventType", EventFile, "if (!IsGDPointRequestKind(eventType, enabled)) return false;"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "Music", EventFile, "music = ReadString(reader, true);"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "Music", LocalZoneFile, "scope.Music = scope.EnterEvent?.ovr_music;"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "Id", EventSinkFile, "save.known_world_zones.Add(incoming.Id);"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "Id", EventSinkFile, "GDPointEventTarget.TryCapture(incoming.Id, out pointTarget)"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "Id", EventSinkFile, "WorldZoneEventTarget.TryCapture(incoming.Id, out worldZoneTarget)"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "Id", EventSinkFile, "zone={incoming.Id}, type={incoming.EventType}"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "Enabled", EventSinkFile, "gameObject.SetActive(incoming.Enabled);"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "Enabled", EventSinkFile, "if (incoming.Enabled) zone.EnableWorldZone();"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "Enabled", EventSinkFile, "if (locked != incoming.Enabled) playerData.SetParam(\"lock_tp\", incoming.Enabled ? 1f : 0f);"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "LockParam", EventSinkFile, "playerData.SetParam(\"lock_tp_param\", (float)incoming.LockParam);"),
            Claim(StateFieldManifest.ZoneNavEventPayloadId, "EventType", EventSinkFile, "type={incoming.EventType}; local audio remains native-owned.")
        };

        private static SourceClaim Claim(string payload, string field, string file, string token) =>
            new SourceClaim(payload, field, file, token);

        private static FieldSpec MessageEnvelope(string type, string capture, string codec) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                StateFieldDisposition.ConsumeAsFraming, true, "Always", capture, codec, string.Empty,
                MessageFile, MessageFile, string.Empty);

        private static FieldSpec MessageDerived(string type, string capture) =>
            new FieldSpec(type, StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                StateFieldDisposition.RecomputeLocally, false, string.Empty, capture, string.Empty,
                string.Empty, MessageFile, string.Empty, string.Empty);

        private static FieldSpec EventFraming(string type, string condition, string capture, string codec) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                StateFieldDisposition.ConsumeAsFraming, true, condition, capture, codec, string.Empty,
                EventFile, EventFile, string.Empty);

        private static FieldSpec EventOperation(string type, string condition, string capture,
            string codec, string effect) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedNavigationOperation,
                StateFieldDisposition.ConsumeAsAdmittedNavigationOperation, true, condition, capture,
                codec, effect, EventFile, EventFile, EventSinkFile);

        private static FieldSpec EventReadOnly(string type, string capture, string codec) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.SenderSessionRuntime,
                StateFieldDisposition.ReadOnlySource, true, "Subtype == 5", capture, codec, string.Empty,
                EventFile, EventFile, string.Empty);

        private static Type PhysicalType(Type recordType, string typeName)
        {
            if (recordType == null || string.IsNullOrEmpty(typeName)) return null;
            if (typeName == "System.Byte[]") return typeof(byte[]);
            if (typeName == "System.Byte") return typeof(byte);
            if (typeName == "System.UInt32") return typeof(uint);
            if (typeName == "System.UInt64") return typeof(ulong);
            if (typeName == "System.Boolean") return typeof(bool);
            if (typeName == "System.Int32") return typeof(int);
            if (typeName == "System.String") return typeof(string);
            return recordType.Assembly.GetType(typeName, false);
        }

        private static Dictionary<string, FieldSpec> FieldsFor(string payloadId) =>
            IsMessagePayload(payloadId) ? MessageFields : IsEventPayload(payloadId) ? EventFields : null;

        private static Dictionary<string, string> PhysicalFor(string payloadId) =>
            IsMessagePayload(payloadId) ? MessagePhysical : IsEventPayload(payloadId) ? EventPhysical : null;

        private static bool IsMessagePayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.ZoneNavMessagePayloadId, StringComparison.OrdinalIgnoreCase);

        private static bool IsEventPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.ZoneNavEventPayloadId, StringComparison.OrdinalIgnoreCase);

        private static StateFieldDiagnostic Diagnostic(string payloadId, string member, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch, payloadId, member, message);
    }
}
