using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent exact vocabulary for the four immutable records in the
    /// version-one full quest body. It pins field ownership, callback evidence,
    /// getter-only logical properties, and every private readonly backing
    /// field, including the closed IList element types. It does not certify the
    /// QuestMessage envelope or native callback atomicity.
    /// </summary>
    internal static class QuestSnapshotWireVocabulary
    {
        private const BindingFlags DeclaredInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags AllInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic;

        private sealed class FieldSpec
        {
            internal FieldSpec(string typeName, StateOwnershipKind owner, StateFieldLane lane,
                StateFieldDisposition disposition, string captureToken, string captureFile,
                string codecToken, string codecFile, string installToken, string installFile)
            {
                TypeName = typeName;
                Owner = owner;
                Lane = lane;
                Disposition = disposition;
                CaptureToken = captureToken;
                CaptureFile = captureFile;
                CodecToken = codecToken;
                CodecFile = codecFile;
                InstallToken = installToken;
                InstallFile = installFile;
            }

            internal string TypeName { get; }
            internal StateOwnershipKind Owner { get; }
            internal StateFieldLane Lane { get; }
            internal StateFieldDisposition Disposition { get; }
            internal string CaptureToken { get; }
            internal string CaptureFile { get; }
            internal string CodecToken { get; }
            internal string CodecFile { get; }
            internal string InstallToken { get; }
            internal string InstallFile { get; }
        }

        private static readonly string[] TaskLogicalNames = { "Id", "State" };
        private static readonly string[] NpcLogicalNames = { "NpcId", "Tasks" };
        private static readonly string[] ActiveLogicalNames = { "QuestId", "State", "StartTime" };
        private static readonly string[] SnapshotLogicalNames =
        {
            "Sequence", "Npcs", "ActiveQuests", "SucceededQuests", "FailedQuests", "ExecutedQuests"
        };

        private static readonly Dictionary<string, FieldSpec> TaskFields = BuildTaskFields();
        private static readonly Dictionary<string, FieldSpec> NpcFields = BuildNpcFields();
        private static readonly Dictionary<string, FieldSpec> ActiveFields = BuildActiveFields();
        private static readonly Dictionary<string, FieldSpec> SnapshotFields = BuildSnapshotFields();

        private static readonly Dictionary<string, string> TaskProperties = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Id"] = "System.String", ["State"] = "System.Int32"
        };
        private static readonly Dictionary<string, string> NpcProperties = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["NpcId"] = "System.String",
            ["Tasks"] = "System.Collections.Generic.IList`1<GraveyardKeeperCoop.Multiplayer.QuestTaskSnapshot>"
        };
        private static readonly Dictionary<string, string> ActiveProperties = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["QuestId"] = "System.String", ["State"] = "System.Int32", ["StartTime"] = "System.Int64"
        };
        private static readonly Dictionary<string, string> SnapshotProperties = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Sequence"] = "System.UInt32",
            ["Npcs"] = "System.Collections.Generic.IList`1<GraveyardKeeperCoop.Multiplayer.QuestNpcSnapshot>",
            ["ActiveQuests"] = "System.Collections.Generic.IList`1<GraveyardKeeperCoop.Multiplayer.QuestActiveSnapshot>",
            ["SucceededQuests"] = "System.Collections.Generic.IList`1<System.String>",
            ["FailedQuests"] = "System.Collections.Generic.IList`1<System.String>",
            ["ExecutedQuests"] = "System.Collections.Generic.IList`1<System.String>"
        };

        private static readonly Dictionary<string, string> TaskPhysical = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["<Id>k__BackingField"] = "System.String",
            ["<State>k__BackingField"] = "System.Int32"
        };
        private static readonly Dictionary<string, string> NpcPhysical = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["<NpcId>k__BackingField"] = "System.String",
            ["<Tasks>k__BackingField"] = "System.Collections.Generic.IList`1<GraveyardKeeperCoop.Multiplayer.QuestTaskSnapshot>"
        };
        private static readonly Dictionary<string, string> ActivePhysical = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["<QuestId>k__BackingField"] = "System.String",
            ["<State>k__BackingField"] = "System.Int32",
            ["<StartTime>k__BackingField"] = "System.Int64"
        };
        private static readonly Dictionary<string, string> SnapshotPhysical = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["<Sequence>k__BackingField"] = "System.UInt32",
            ["<Npcs>k__BackingField"] = "System.Collections.Generic.IList`1<GraveyardKeeperCoop.Multiplayer.QuestNpcSnapshot>",
            ["<ActiveQuests>k__BackingField"] = "System.Collections.Generic.IList`1<GraveyardKeeperCoop.Multiplayer.QuestActiveSnapshot>",
            ["<SucceededQuests>k__BackingField"] = "System.Collections.Generic.IList`1<System.String>",
            ["<FailedQuests>k__BackingField"] = "System.Collections.Generic.IList`1<System.String>",
            ["<ExecutedQuests>k__BackingField"] = "System.Collections.Generic.IList`1<System.String>"
        };

        // Resolve each runtime type once. Per-boundary checks use these cached
        // Types and StateFieldRecordGuard's exact (payload, Type) verdict cache.
        private static readonly Assembly RecordAssembly = typeof(QuestSnapshotWireVocabulary).Assembly;
        private static readonly Type TaskRecordType = RecordAssembly.GetType(
            "GraveyardKeeperCoop.Multiplayer.QuestTaskSnapshot", false);
        private static readonly Type NpcRecordType = RecordAssembly.GetType(
            "GraveyardKeeperCoop.Multiplayer.QuestNpcSnapshot", false);
        private static readonly Type ActiveRecordType = RecordAssembly.GetType(
            "GraveyardKeeperCoop.Multiplayer.QuestActiveSnapshot", false);
        private static readonly Type SnapshotRecordType = RecordAssembly.GetType(
            "GraveyardKeeperCoop.Multiplayer.QuestSnapshot", false);

        internal static bool IsPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.QuestTaskSnapshotPayloadId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(payloadId?.Trim(), StateFieldManifest.QuestNpcSnapshotPayloadId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(payloadId?.Trim(), StateFieldManifest.QuestActiveSnapshotPayloadId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(payloadId?.Trim(), StateFieldManifest.QuestSnapshotPayloadId, StringComparison.OrdinalIgnoreCase);

        internal static bool EnsureAllCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.QuestTaskSnapshotPayloadId, TaskRecordType) &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.QuestNpcSnapshotPayloadId, NpcRecordType) &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.QuestActiveSnapshotPayloadId, ActiveRecordType) &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.QuestSnapshotPayloadId, SnapshotRecordType);

        internal static string[] GetExpectedPhysicalFields(string payloadId)
        {
            Dictionary<string, string> fields = PhysicalFieldsFor(payloadId);
            if (fields == null) return new string[0];
            var result = new List<string>(fields.Keys);
            result.Sort(StringComparer.Ordinal);
            return result.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateManifest(string payloadId, IList<StateFieldRule> rules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            Dictionary<string, FieldSpec> expected = FieldsFor(payloadId);
            if (expected == null) return diagnostics.ToArray();
            string[] logicalNames = LogicalNamesFor(payloadId);
            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            if (rules != null)
            {
                for (int index = 0; index < rules.Count; index++)
                {
                    StateFieldRule rule = rules[index];
                    if (rule == null || string.IsNullOrEmpty(rule.FieldName)) continue;
                    if (actual.ContainsKey(rule.FieldName))
                        diagnostics.Add(Diagnostic(payloadId, rule.FieldName,
                            "quest snapshot logical member is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }
            }

            foreach (string name in logicalNames)
            {
                if (!expected.TryGetValue(name, out FieldSpec spec))
                {
                    diagnostics.Add(Diagnostic(payloadId, name,
                        "the independent quest vocabulary has no mapping for a required logical member"));
                    continue;
                }
                if (!actual.TryGetValue(name, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, name, "the pinned quest snapshot requires this logical field"));
                    continue;
                }
                if (rule.Ownership != spec.Owner || rule.Lane != spec.Lane ||
                    rule.Disposition != spec.Disposition || !rule.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.QuestSnapshotWireField ||
                    !string.Equals(rule.AnchorName, name, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureToken, spec.CaptureToken, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureFile, spec.CaptureFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecToken, spec.CodecToken, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecFile, spec.CodecFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallToken, spec.InstallToken, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallFile, spec.InstallFile, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payloadId, name,
                        "owner, lane, disposition, serialization or capture/codec/install mapping differs from the independent quest vocabulary"));
                actual.Remove(name);
            }
            foreach (KeyValuePair<string, StateFieldRule> unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key,
                    "logical member is outside the pinned quest snapshot vocabulary"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (FieldsFor(payloadId) == null) return diagnostics.ToArray();
            string expectedName = RecordNameFor(payloadId);
            Dictionary<string, FieldSpec> fieldSpecs = FieldsFor(payloadId);
            Dictionary<string, string> logicalShape = PropertiesFor(payloadId);
            Dictionary<string, string> expectedPhysical = PhysicalFieldsFor(payloadId);
            string[] logicalNames = LogicalNamesFor(payloadId);
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, expectedName, "the quest snapshot wire-record type is unavailable"));
                return diagnostics.ToArray();
            }

            if (recordType.Name != expectedName || recordType.Namespace != "GraveyardKeeperCoop.Multiplayer" ||
                !recordType.IsNotPublic || !recordType.IsSealed || recordType.BaseType != typeof(object))
                diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                    "runtime type is not the pinned internal sealed quest snapshot record"));

            foreach (string name in logicalNames)
            {
                if (!fieldSpecs.TryGetValue(name, out FieldSpec spec))
                    diagnostics.Add(Diagnostic(payloadId, name,
                        "quest field mapping table is missing a member required by the independent schema"));
                else if (!logicalShape.TryGetValue(name, out string shape) ||
                    !string.Equals(spec.TypeName, shape, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payloadId, name,
                        "quest mapping-table type differs from the independent exact property schema"));
            }
            foreach (string name in fieldSpecs.Keys)
                if (Array.IndexOf(logicalNames, name) < 0)
                    diagnostics.Add(Diagnostic(payloadId, name,
                        "quest mapping table contains a member outside the independent schema"));

            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(AllInstance))
            {
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(Diagnostic(payloadId, property.Name,
                        "quest record declares a duplicate logical property"));
                else properties.Add(property.Name, property);
            }
            foreach (KeyValuePair<string, string> expected in logicalShape)
            {
                if (!properties.TryGetValue(expected.Key, out PropertyInfo property))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, expected.Key, "the pinned quest logical property is missing"));
                    continue;
                }
                if (!string.Equals(TypeSignature(property.PropertyType), expected.Value, StringComparison.Ordinal) ||
                    property.GetIndexParameters().Length != 0 || property.GetMethod == null ||
                    !property.GetMethod.IsPublic || property.GetMethod.IsStatic || property.SetMethod != null)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, expected.Key,
                        "quest property type, closed generic argument, or immutable getter-only shape changed"));
            }
            foreach (KeyValuePair<string, PropertyInfo> actual in properties)
                if (!logicalShape.ContainsKey(actual.Key))
                    diagnostics.Add(Diagnostic(payloadId, actual.Key,
                        "quest record has an unclassified logical property"));

            var physical = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type current = recordType; current != null && current != typeof(object); current = current.BaseType)
                foreach (FieldInfo field in current.GetFields(DeclaredInstance))
                    if (physical.ContainsKey(field.Name))
                        diagnostics.Add(Diagnostic(payloadId, field.Name,
                            "quest record shadows an inherited or declared field"));
                    else physical.Add(field.Name, field);

            foreach (KeyValuePair<string, string> expected in expectedPhysical)
            {
                if (!physical.TryGetValue(expected.Key, out FieldInfo field))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, expected.Key, "the exact quest physical backing field is missing"));
                    continue;
                }
                if (!field.IsPrivate || field.IsStatic || !field.IsInitOnly ||
                    !string.Equals(TypeSignature(field.FieldType), expected.Value, StringComparison.Ordinal))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, expected.Key,
                        "quest physical field visibility, readonly status or CLR type changed"));
            }
            foreach (KeyValuePair<string, FieldInfo> actual in physical)
                if (!expectedPhysical.ContainsKey(actual.Key))
                    diagnostics.Add(Diagnostic(payloadId, actual.Key,
                        "quest record has an unclassified physical field"));
            return diagnostics.ToArray();
        }

        internal static bool IsExactLogicalField(string payloadId, string fieldName) =>
            FieldsFor(payloadId)?.ContainsKey(fieldName ?? string.Empty) == true;

        private static Dictionary<string, FieldSpec> FieldsFor(string payloadId)
        {
            if (IsTaskPayload(payloadId)) return TaskFields;
            if (IsNpcPayload(payloadId)) return NpcFields;
            if (IsActivePayload(payloadId)) return ActiveFields;
            return IsSnapshotPayload(payloadId) ? SnapshotFields : null;
        }

        private static Dictionary<string, string> PropertiesFor(string payloadId)
        {
            if (IsTaskPayload(payloadId)) return TaskProperties;
            if (IsNpcPayload(payloadId)) return NpcProperties;
            if (IsActivePayload(payloadId)) return ActiveProperties;
            return IsSnapshotPayload(payloadId) ? SnapshotProperties : null;
        }

        private static Dictionary<string, string> PhysicalFieldsFor(string payloadId)
        {
            if (IsTaskPayload(payloadId)) return TaskPhysical;
            if (IsNpcPayload(payloadId)) return NpcPhysical;
            if (IsActivePayload(payloadId)) return ActivePhysical;
            return IsSnapshotPayload(payloadId) ? SnapshotPhysical : null;
        }

        private static string[] LogicalNamesFor(string payloadId)
        {
            if (IsTaskPayload(payloadId)) return TaskLogicalNames;
            if (IsNpcPayload(payloadId)) return NpcLogicalNames;
            if (IsActivePayload(payloadId)) return ActiveLogicalNames;
            return IsSnapshotPayload(payloadId) ? SnapshotLogicalNames : Array.Empty<string>();
        }

        private static string RecordNameFor(string payloadId)
        {
            if (IsTaskPayload(payloadId)) return "QuestTaskSnapshot";
            if (IsNpcPayload(payloadId)) return "QuestNpcSnapshot";
            if (IsActivePayload(payloadId)) return "QuestActiveSnapshot";
            return "QuestSnapshot";
        }

        private static bool IsTaskPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.QuestTaskSnapshotPayloadId, StringComparison.OrdinalIgnoreCase);
        private static bool IsNpcPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.QuestNpcSnapshotPayloadId, StringComparison.OrdinalIgnoreCase);
        private static bool IsActivePayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.QuestActiveSnapshotPayloadId, StringComparison.OrdinalIgnoreCase);
        private static bool IsSnapshotPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.QuestSnapshotPayloadId, StringComparison.OrdinalIgnoreCase);

        private static StateFieldDiagnostic Diagnostic(string payload, string field, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch, payload, field, message);

        private static string TypeSignature(Type type)
        {
            if (type.IsArray)
                return TypeSignature(type.GetElementType()) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
            if (type.IsGenericType)
            {
                Type definition = type.GetGenericTypeDefinition();
                if (type.ContainsGenericParameters)
                    return definition.FullName + "<open>";
                Type[] arguments = type.GetGenericArguments();
                var signature = new System.Text.StringBuilder(definition.FullName).Append('<');
                for (int index = 0; index < arguments.Length; index++)
                {
                    if (index > 0) signature.Append(',');
                    signature.Append(TypeSignature(arguments[index]));
                }
                return signature.Append('>').ToString();
            }
            return type.FullName ?? type.Name;
        }

        private static Dictionary<string, FieldSpec> BuildTaskFields()
        {
            const string capture = "Multiplayer/Progression/QuestSnapshotState.cs";
            const string codec = "Multiplayer/Progression/QuestSnapshotCodec.cs";
            const string install = "Multiplayer/Progression/QuestSync.Snapshots.cs";
            return new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["Id"] = Campaign("System.String", "tasks.Add(new QuestTaskSnapshot(task.id, (int)task.state));",
                    "WriteString(writer, task.Id);", "id = task.Id", capture, codec, install),
                ["State"] = Campaign("System.Int32", "tasks.Add(new QuestTaskSnapshot(task.id, (int)task.state));",
                    "writer.Write((byte)task.State);", "state = (KnownNPC.TaskState.State)task.State", capture, codec, install)
            };
        }

        private static Dictionary<string, FieldSpec> BuildNpcFields()
        {
            const string capture = "Multiplayer/Progression/QuestSnapshotState.cs";
            const string codec = "Multiplayer/Progression/QuestSnapshotCodec.cs";
            const string install = "Multiplayer/Progression/QuestSync.Snapshots.cs";
            return new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["NpcId"] = Campaign("System.String", "npcs.Add(new QuestNpcSnapshot(npc.npc_id, tasks));",
                    "WriteString(writer, npc.NpcId);", "npc.npc_id = record.NpcId;", capture, codec, install),
                ["Tasks"] = Recurse("System.Collections.Generic.IList`1<GraveyardKeeperCoop.Multiplayer.QuestTaskSnapshot>",
                    "npcs.Add(new QuestNpcSnapshot(npc.npc_id, tasks));",
                    "writer.Write((ushort)npc.Tasks.Count);", capture, codec)
            };
        }

        private static Dictionary<string, FieldSpec> BuildActiveFields()
        {
            const string capture = "Multiplayer/Progression/QuestSnapshotState.cs";
            const string codec = "Multiplayer/Progression/QuestSnapshotCodec.cs";
            const string install = "Multiplayer/Progression/QuestSync.Snapshots.cs";
            return new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["QuestId"] = Campaign("System.String",
                    "active.Add(new QuestActiveSnapshot(quest.definition.id, (int)quest.state, quest.start_time));",
                    "WriteString(writer, quest.QuestId);",
                    "candidate.definition = definitions[i];", capture, codec, install),
                ["State"] = Campaign("System.Int32",
                    "active.Add(new QuestActiveSnapshot(quest.definition.id, (int)quest.state, quest.start_time));",
                    "writer.Write(unchecked((byte)quest.State));", "state = (QuestState.State)record.State", capture, codec, install),
                ["StartTime"] = Campaign("System.Int64",
                    "active.Add(new QuestActiveSnapshot(quest.definition.id, (int)quest.state, quest.start_time));",
                    "writer.Write(quest.StartTime);", "start_time = record.StartTime", capture, codec, install)
            };
        }

        private static Dictionary<string, FieldSpec> BuildSnapshotFields()
        {
            const string capture = "Multiplayer/Progression/QuestSnapshotState.cs";
            const string codec = "Multiplayer/Progression/QuestSnapshotCodec.cs";
            const string install = "Multiplayer/Progression/QuestSync.Snapshots.cs";
            return new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["Sequence"] = Framing("System.UInt32", "Sequence = sequence;", "writer.Write(snapshot.Sequence);", codec, codec),
                ["Npcs"] = Recurse("System.Collections.Generic.IList`1<GraveyardKeeperCoop.Multiplayer.QuestNpcSnapshot>",
                    "var npcs = new List<QuestNpcSnapshot>(npcItems.Length);", "writer.Write((ushort)snapshot.Npcs.Count);", capture, codec),
                ["ActiveQuests"] = Recurse("System.Collections.Generic.IList`1<GraveyardKeeperCoop.Multiplayer.QuestActiveSnapshot>",
                    "var active = new List<QuestActiveSnapshot>(activeItems.Length);", "writer.Write((ushort)snapshot.ActiveQuests.Count);", capture, codec),
                ["SucceededQuests"] = Campaign("System.Collections.Generic.IList`1<System.String>", "Unique(succeededItems)",
                    "WriteStrings(writer, snapshot.SucceededQuests);", "native.Succeeded.AddRange(succeeded);", capture, codec, install),
                ["FailedQuests"] = Campaign("System.Collections.Generic.IList`1<System.String>", "Unique(failedItems)",
                    "WriteStrings(writer, snapshot.FailedQuests);", "native.Failed.AddRange(failed);", capture, codec, install),
                ["ExecutedQuests"] = Campaign("System.Collections.Generic.IList`1<System.String>", "Unique(executedItems)",
                    "WriteStrings(writer, snapshot.ExecutedQuests);", "native.Executed.AddRange(executed);", capture, codec, install)
            };
        }

        private static FieldSpec Framing(string typeName, string captureToken, string codecToken,
            string captureFile, string codecFile) => new FieldSpec(typeName,
                StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                StateFieldDisposition.ConsumeAsFraming, captureToken, captureFile,
                codecToken, codecFile, string.Empty, string.Empty);

        private static FieldSpec Campaign(string typeName, string captureToken, string codecToken,
            string installToken, string captureFile, string codecFile, string installFile) =>
            new FieldSpec(typeName, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                StateFieldDisposition.InstallAuthoritative, captureToken, captureFile,
                codecToken, codecFile, installToken, installFile);

        private static FieldSpec Recurse(string typeName, string captureToken, string codecToken,
            string captureFile, string codecFile) => new FieldSpec(typeName,
                StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                StateFieldDisposition.RecurseIntoChildren, captureToken, captureFile,
                codecToken, codecFile, string.Empty, string.Empty);
    }
}
