using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent exact vocabulary for the GQST outer record and its five-way
    /// event union. The envelope's private payload is framing bytes; only the
    /// decoded event record carries campaign facts, and the derived outer
    /// sequence/subtype projections do not add serialized fields.
    /// </summary>
    internal static class QuestMessageWireVocabulary
    {
        private const BindingFlags InstanceMembers = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private sealed class FieldSpec
        {
            internal FieldSpec(string typeName, StateOwnershipKind owner,
                StateFieldLane lane, StateFieldDisposition disposition,
                bool serialized, string condition, string captureToken,
                string codecToken, string installToken, string captureFile,
                string codecFile, string installFile, bool property)
            {
                TypeName = typeName;
                Owner = owner;
                Lane = lane;
                Disposition = disposition;
                Serialized = serialized;
                Condition = condition ?? string.Empty;
                CaptureToken = captureToken ?? string.Empty;
                CodecToken = codecToken ?? string.Empty;
                InstallToken = installToken ?? string.Empty;
                CaptureFile = captureFile ?? string.Empty;
                CodecFile = codecFile ?? string.Empty;
                InstallFile = installFile ?? string.Empty;
                Property = property;
            }

            internal string TypeName { get; }
            internal StateOwnershipKind Owner { get; }
            internal StateFieldLane Lane { get; }
            internal StateFieldDisposition Disposition { get; }
            internal bool Serialized { get; }
            internal string Condition { get; }
            internal string CaptureToken { get; }
            internal string CodecToken { get; }
            internal string InstallToken { get; }
            internal string CaptureFile { get; }
            internal string CodecFile { get; }
            internal string InstallFile { get; }
            internal bool Property { get; }
        }

        private const string EnvelopeFile = "Multiplayer/Progression/QuestMessageCodec.cs";
        private const string EventFile = "Multiplayer/Progression/QuestEventCodec.cs";
        private const string EventSinkFile = "Multiplayer/Progression/QuestSync.cs";

        private static readonly Dictionary<string, FieldSpec> MessageFields = BuildMessageFields();
        private static readonly Dictionary<string, FieldSpec> EventFields = BuildEventFields();
        private static readonly Assembly RecordAssembly = typeof(QuestMessageWireVocabulary).Assembly;
        private static readonly Type MessageRecordType = RecordAssembly.GetType(
            "GraveyardKeeperCoop.Multiplayer.QuestMessage", false);
        private static readonly Type EventRecordType = RecordAssembly.GetType(
            "GraveyardKeeperCoop.Multiplayer.QuestEvent", false);

        internal static bool IsPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.QuestMessagePayloadId,
                StringComparison.OrdinalIgnoreCase) ||
            string.Equals(payloadId?.Trim(), StateFieldManifest.QuestEventPayloadId,
                StringComparison.OrdinalIgnoreCase);

        internal static bool IsExactLogicalField(string payloadId, string fieldName) =>
            FieldsFor(payloadId)?.ContainsKey(fieldName ?? string.Empty) == true;

        internal static bool EnsureAllCoverage() =>
            EnsureMessageCoverage() && EnsureEventCoverage();

        internal static bool EnsureMessageCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.QuestMessagePayloadId, MessageRecordType);

        internal static bool EnsureEventCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.QuestEventPayloadId, EventRecordType);

        internal static string[] GetExpectedPhysicalFields(string payloadId)
        {
            Dictionary<string, FieldSpec> specs = FieldsFor(payloadId);
            if (specs == null) return new string[0];
            var names = new List<string>();
            foreach (KeyValuePair<string, FieldSpec> pair in specs)
                names.Add(pair.Value.Property ? "<" + pair.Key + ">k__BackingField" : pair.Key);
            names.Sort(StringComparer.Ordinal);
            return names.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateManifest(string payloadId,
            IList<StateFieldRule> rules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            Dictionary<string, FieldSpec> expected = FieldsFor(payloadId);
            if (expected == null) return diagnostics.ToArray();

            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            if (rules != null)
            {
                for (int index = 0; index < rules.Count; index++)
                {
                    StateFieldRule rule = rules[index];
                    if (rule == null || string.IsNullOrEmpty(rule.FieldName)) continue;
                    if (actual.ContainsKey(rule.FieldName))
                        diagnostics.Add(Diagnostic(payloadId, rule.FieldName,
                            "GQST wire member is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }
            }

            foreach (KeyValuePair<string, FieldSpec> pair in expected)
            {
                if (!actual.TryGetValue(pair.Key, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, pair.Key, "the pinned GQST record requires this member"));
                    continue;
                }
                FieldSpec spec = pair.Value;
                if (rule.Ownership != spec.Owner || rule.Lane != spec.Lane ||
                    rule.Disposition != spec.Disposition || rule.Serialized != spec.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.QuestMessageWireField ||
                    !string.Equals(rule.AnchorName, pair.Key, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureToken, spec.CaptureToken, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecToken, spec.CodecToken, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallToken, spec.InstallToken, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureFile, spec.CaptureFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecFile, spec.CodecFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallFile, spec.InstallFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.SerializationCondition, spec.Condition, StringComparison.Ordinal))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                        payloadId, pair.Key,
                        "owner, lane, disposition, conditional serialization, anchor or capture/codec/install mapping differs from the independent GQST vocabulary"));
                actual.Remove(pair.Key);
            }
            foreach (KeyValuePair<string, StateFieldRule> unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key,
                    "member is outside the pinned GQST record vocabulary"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            Dictionary<string, FieldSpec> specs = FieldsFor(payloadId);
            if (specs == null) return diagnostics.ToArray();
            string expectedName = IsMessagePayload(payloadId) ? "QuestMessage" : "QuestEvent";
            string expectedNamespace = "GraveyardKeeperCoop.Multiplayer";
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, expectedName, "the exact GQST record type is unavailable"));
                return diagnostics.ToArray();
            }
            if (recordType.Name != expectedName || recordType.Namespace != expectedNamespace ||
                !recordType.IsNotPublic || !recordType.IsSealed || recordType.BaseType != typeof(object))
                diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                    "runtime type is not the pinned internal sealed GQST record"));

            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(InstanceMembers))
            {
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(Diagnostic(payloadId, property.Name,
                        "GQST record declares a duplicate logical property"));
                else properties.Add(property.Name, property);
            }
            var fields = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type current = recordType; current != null && current != typeof(object); current = current.BaseType)
                foreach (FieldInfo field in current.GetFields(InstanceMembers))
                    if (fields.ContainsKey(field.Name))
                        diagnostics.Add(Diagnostic(payloadId, field.Name,
                            "GQST record shadows an inherited or declared field"));
                    else fields.Add(field.Name, field);

            var expectedProperties = new HashSet<string>(StringComparer.Ordinal);
            var expectedFields = new HashSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, FieldSpec> pair in specs)
            {
                string fieldName = pair.Value.Property ? "<" + pair.Key + ">k__BackingField" : pair.Key;
                expectedFields.Add(fieldName);
                if (pair.Value.Property)
                {
                    expectedProperties.Add(pair.Key);
                    if (!properties.TryGetValue(pair.Key, out PropertyInfo property))
                    {
                        diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                            payloadId, pair.Key, "the pinned GQST logical property is missing"));
                    }
                    else if (!string.Equals(TypeSignature(property.PropertyType), pair.Value.TypeName, StringComparison.Ordinal) ||
                        property.GetIndexParameters().Length != 0 || property.GetMethod == null ||
                        !property.GetMethod.IsPublic || property.GetMethod.IsStatic || property.SetMethod != null)
                    {
                        diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                            payloadId, pair.Key, "GQST property type or public getter-only shape changed"));
                    }
                }

                if (!fields.TryGetValue(fieldName, out FieldInfo physical))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, pair.Key, "the exact GQST physical field is missing"));
                }
                else if (!physical.IsPrivate || physical.IsStatic || !physical.IsInitOnly ||
                    !string.Equals(TypeSignature(physical.FieldType), pair.Value.TypeName, StringComparison.Ordinal))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, pair.Key, "GQST physical field name, visibility, readonly status or CLR type changed"));
                }
            }
            foreach (KeyValuePair<string, PropertyInfo> actual in properties)
                if (!expectedProperties.Contains(actual.Key))
                    diagnostics.Add(Diagnostic(payloadId, actual.Key,
                        "GQST record has an unclassified logical property"));
            foreach (KeyValuePair<string, FieldInfo> actual in fields)
                if (!expectedFields.Contains(actual.Key))
                    diagnostics.Add(Diagnostic(payloadId, actual.Key,
                        "GQST record has an unclassified physical field"));
            return diagnostics.ToArray();
        }

        private static Dictionary<string, FieldSpec> BuildMessageFields()
        {
            return new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["LobbyId"] = Framing("System.UInt64", "LobbyId = lobbyId;", "writer.Write(lobbyId);"),
                ["HostSteamId"] = Framing("System.UInt64", "HostSteamId = hostId;", "writer.Write(hostId);"),
                ["Epoch"] = Framing("System.UInt64", "Epoch = epoch;", "writer.Write(epoch);"),
                ["ActorSteamId"] = Framing("System.UInt64", "ActorSteamId = actorId;", "writer.Write(actorId);"),
                ["Sequence"] = Derived("System.UInt32", "sequence = snapshot.Sequence;"),
                ["Subtype"] = Derived("System.Byte", "subtype = questEvent.Subtype;"),
                ["payload"] = new FieldSpec("System.Byte[]", StateOwnershipKind.SessionRuntime,
                    StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming, true, "Always",
                    "payload = (byte[])body.Clone();", "writer.Write(frozen);", string.Empty,
                    EnvelopeFile, EnvelopeFile, string.Empty, false)
            };
        }

        private static Dictionary<string, FieldSpec> BuildEventFields()
        {
            return new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["Subtype"] = EventFraming("System.Byte", "Subtype = subtype;", "writer.Write(subtype);", "Always"),
                ["Sequence"] = EventFraming("System.UInt32", "Sequence = sequence;", "writer.Write(sequence);", "Always"),
                ["Id"] = EventCampaign("System.String", "Id = id;", "WriteId(writer, encodedId);", "Always",
                    "currentQuests.Add(candidate);"),
                ["TaskId"] = EventCampaign("System.String", "TaskId = taskId;",
                    "if (subtype == 1) { WriteId(writer, encodedTask); writer.Write((byte)taskState); }", "Subtype == 1",
                    "npc.SetQuestState(taskId, state);"),
                ["TaskState"] = EventCampaign("System.Int32", "TaskState = taskState;",
                    "if (subtype == 1) { WriteId(writer, encodedTask); writer.Write((byte)taskState); }", "Subtype == 1",
                    "npc.SetQuestState(taskId, state);"),
                ["Succeeded"] = EventCampaign("System.Boolean", "Succeeded = succeeded;",
                    "else if (subtype == 5) writer.Write(succeeded);", "Subtype == 5",
                    "completed.Add(questId);")
            };
        }

        private static FieldSpec Framing(string type, string capture, string codec) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                StateFieldDisposition.ConsumeAsFraming, true, "Always", capture, codec,
                string.Empty, EnvelopeFile, EnvelopeFile, string.Empty, true);

        private static FieldSpec Derived(string type, string capture) =>
            new FieldSpec(type, StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                StateFieldDisposition.RecomputeLocally, false, string.Empty, capture, string.Empty,
                string.Empty, EnvelopeFile, string.Empty, string.Empty, true);

        private static FieldSpec EventFraming(string type, string capture, string codec, string condition) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                StateFieldDisposition.ConsumeAsFraming, true, condition, capture, codec,
                string.Empty, EventFile, EventFile, string.Empty, true);

        private static FieldSpec EventCampaign(string type, string capture, string codec,
            string condition, string install) =>
            new FieldSpec(type, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                StateFieldDisposition.InstallAuthoritative, true, condition, capture, codec,
                install, EventFile, EventFile, EventSinkFile, true);

        private static Dictionary<string, FieldSpec> FieldsFor(string payloadId)
        {
            if (IsMessagePayload(payloadId)) return MessageFields;
            if (IsEventPayload(payloadId)) return EventFields;
            return null;
        }

        private static bool IsMessagePayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.QuestMessagePayloadId,
                StringComparison.OrdinalIgnoreCase);

        private static bool IsEventPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.QuestEventPayloadId,
                StringComparison.OrdinalIgnoreCase);

        private static string TypeSignature(Type type) =>
            BaselineEnvelopeWireProtocolVocabulary.TypeSignature(type);

        private static StateFieldDiagnostic Diagnostic(string payload, string field, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                payload, field, message);
    }
}
