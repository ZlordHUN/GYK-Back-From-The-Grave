using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Exact logical and physical vocabulary for the worker-entry and complete
    /// registry snapshot records. The map keeps each worker attribute named;
    /// Count is framing derived from Entries. It does not certify transport
    /// queue delivery, worker-item custody, or the native worker producer lane.
    /// </summary>
    internal static class WorkerRegistryWireVocabulary
    {
        private const BindingFlags DeclaredInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags AllInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic;

        private sealed class FieldSpec
        {
            internal FieldSpec(string typeName, StateOwnershipKind owner, StateFieldLane lane,
                StateFieldDisposition disposition, string capture, string captureFile,
                string codec, string codecFile, string install, string installFile)
            {
                TypeName = typeName;
                Owner = owner;
                Lane = lane;
                Disposition = disposition;
                CaptureToken = capture;
                CaptureFile = captureFile;
                CodecToken = codec;
                CodecFile = codecFile;
                InstallToken = install;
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

        private static readonly Dictionary<string, FieldSpec> EntryFields = BuildEntryFields();
        private static readonly Dictionary<string, FieldSpec> SnapshotFields = BuildSnapshotFields();
        private static readonly Dictionary<string, string> EntryProperties = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Id"] = "System.String", ["WorkerUniqueId"] = "System.Int64",
            ["ForceK"] = "System.Boolean", ["ForcedK"] = "System.Single",
            ["WgoUniqueId"] = "System.Int64", ["JoinStateKnown"] = "System.Boolean",
            ["Active"] = "System.Boolean", ["LinkedWorkbenchUniqueId"] = "System.Int64"
        };
        private static readonly Dictionary<string, string> SnapshotProperties = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["LobbyId"] = "System.UInt64", ["HostSteamId"] = "System.UInt64",
            ["Epoch"] = "System.UInt64", ["Sequence"] = "System.UInt64",
            ["LastUniqueId"] = "System.Int64", ["Count"] = "System.Int32"
        };
        private static readonly Dictionary<string, string> EntryPhysical = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["<Id>k__BackingField"] = "System.String", ["<WorkerUniqueId>k__BackingField"] = "System.Int64",
            ["<ForceK>k__BackingField"] = "System.Boolean", ["<ForcedK>k__BackingField"] = "System.Single",
            ["<WgoUniqueId>k__BackingField"] = "System.Int64", ["<JoinStateKnown>k__BackingField"] = "System.Boolean",
            ["<Active>k__BackingField"] = "System.Boolean", ["<LinkedWorkbenchUniqueId>k__BackingField"] = "System.Int64"
        };
        private static readonly Dictionary<string, string> SnapshotPhysical = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["<LobbyId>k__BackingField"] = "System.UInt64", ["<HostSteamId>k__BackingField"] = "System.UInt64",
            ["<Epoch>k__BackingField"] = "System.UInt64", ["<Sequence>k__BackingField"] = "System.UInt64",
            ["<LastUniqueId>k__BackingField"] = "System.Int64",
            ["entries"] = "GraveyardKeeperCoop.Multiplayer.WorkerRegistryEntry[]"
        };
        private static readonly Type EntryRecordType = typeof(WorkerRegistryWireVocabulary).Assembly.GetType(
            "GraveyardKeeperCoop.Multiplayer.WorkerRegistryEntry", false);
        private static readonly Type SnapshotRecordType = typeof(WorkerRegistryWireVocabulary).Assembly.GetType(
            "GraveyardKeeperCoop.Multiplayer.WorkerRegistrySnapshot", false);

        internal static bool IsPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.WorkerRegistryEntryPayloadId,
                StringComparison.OrdinalIgnoreCase) ||
            string.Equals(payloadId?.Trim(), StateFieldManifest.WorkerRegistrySnapshotPayloadId,
                StringComparison.OrdinalIgnoreCase);

        internal static bool EnsureAllCoverage()
        {
            return StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WorkerRegistryEntryPayloadId, EntryRecordType) &&
                StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.WorkerRegistrySnapshotPayloadId, SnapshotRecordType);
        }

        internal static string[] GetExpectedPhysicalFields(string payloadId)
        {
            var fields = new List<string>();
            if (IsEntryPayload(payloadId))
            {
                foreach (string name in EntryPhysical.Keys) fields.Add(name);
            }
            else if (IsSnapshotPayload(payloadId))
            {
                foreach (string name in SnapshotPhysical.Keys) fields.Add(name);
            }
            fields.Sort(StringComparer.Ordinal);
            return fields.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateManifest(string payloadId, IList<StateFieldRule> rules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            Dictionary<string, FieldSpec> expected = FieldsFor(payloadId);
            if (expected == null) return diagnostics.ToArray();
            string[] logicalNames = LogicalFieldsFor(payloadId);
            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            if (rules != null)
            {
                for (int index = 0; index < rules.Count; index++)
                {
                    StateFieldRule rule = rules[index];
                    if (rule == null || string.IsNullOrEmpty(rule.FieldName)) continue;
                    if (actual.ContainsKey(rule.FieldName))
                        diagnostics.Add(Diagnostic(payloadId, rule.FieldName,
                            "worker registry logical member is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }
            }
            foreach (string logicalName in logicalNames)
            {
                if (!expected.TryGetValue(logicalName, out FieldSpec spec))
                {
                    diagnostics.Add(Diagnostic(payloadId, logicalName,
                        "the independent worker vocabulary has no pinned role mapping for this logical member"));
                    continue;
                }
                if (!actual.TryGetValue(logicalName, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, logicalName, "the pinned worker record requires this logical member"));
                    continue;
                }
                if (rule.Ownership != spec.Owner || rule.Lane != spec.Lane ||
                    rule.Disposition != spec.Disposition || !rule.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.WorkerRegistryWireField ||
                    !string.Equals(rule.AnchorName, logicalName, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureToken, spec.CaptureToken, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureFile, spec.CaptureFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecToken, spec.CodecToken, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecFile, spec.CodecFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallToken, spec.InstallToken, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallFile, spec.InstallFile, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payloadId, logicalName,
                        "owner, lane, disposition, role sites or named worker field mapping differs from the pinned vocabulary"));
                actual.Remove(logicalName);
            }
            foreach (KeyValuePair<string, StateFieldRule> unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key,
                    "logical member is outside the pinned worker registry vocabulary"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (FieldsFor(payloadId) == null) return diagnostics.ToArray();
            string expectedType = IsEntryPayload(payloadId) ? "WorkerRegistryEntry" : "WorkerRegistrySnapshot";
            Dictionary<string, FieldSpec> fieldSpecs = FieldsFor(payloadId);
            Dictionary<string, string> logicalShape = LogicalPropertiesFor(payloadId);
            Dictionary<string, string> expectedPhysical = PhysicalFieldsFor(payloadId);
            string[] logicalNames = LogicalFieldsFor(payloadId);
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, expectedType, "the worker registry wire-record type is unavailable"));
                return diagnostics.ToArray();
            }
            if (recordType.Name != expectedType || recordType.Namespace != "GraveyardKeeperCoop.Multiplayer" ||
                !recordType.IsNotPublic || !recordType.IsSealed || recordType.BaseType != typeof(object))
                diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                    "runtime type is not the pinned internal sealed worker registry record"));

            foreach (string name in logicalNames)
            {
                if (!fieldSpecs.TryGetValue(name, out FieldSpec spec))
                    diagnostics.Add(Diagnostic(payloadId, name,
                        "the worker mapping table is missing a member required by the independent schema"));
                else if (!string.Equals(spec.TypeName, LogicalTypeFor(payloadId, name), StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payloadId, name,
                        "the worker mapping-table type differs from the independent exact schema"));
            }
            foreach (string name in fieldSpecs.Keys)
                if (Array.IndexOf(logicalNames, name) < 0)
                    diagnostics.Add(Diagnostic(payloadId, name,
                        "worker mapping table contains a member outside the independent schema"));
            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(AllInstance))
            {
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(Diagnostic(payloadId, property.Name,
                        "the worker registry record declares a duplicate logical property"));
                else properties.Add(property.Name, property);
            }
            foreach (KeyValuePair<string, string> pair in logicalShape)
            {
                if (!properties.TryGetValue(pair.Key, out PropertyInfo property))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, pair.Key, "the pinned worker logical property is missing"));
                    continue;
                }
                if (!string.Equals(TypeSignature(property.PropertyType), pair.Value, StringComparison.Ordinal) ||
                    property.GetIndexParameters().Length != 0 || property.GetMethod == null ||
                    !property.GetMethod.IsPublic || property.SetMethod != null)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, pair.Key, "the worker property type or immutable getter-only shape changed"));
            }
            foreach (KeyValuePair<string, PropertyInfo> pair in properties)
                if (!logicalShape.ContainsKey(pair.Key))
                    diagnostics.Add(Diagnostic(payloadId, pair.Key,
                        "worker registry record has an unclassified logical property"));

            var physical = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type current = recordType; current != null && current != typeof(object); current = current.BaseType)
                foreach (FieldInfo field in current.GetFields(DeclaredInstance))
                    if (physical.ContainsKey(field.Name))
                        diagnostics.Add(Diagnostic(payloadId, field.Name,
                            "worker registry record shadows an inherited or declared field"));
                    else physical.Add(field.Name, field);
            foreach (KeyValuePair<string, string> pair in expectedPhysical)
            {
                if (!physical.TryGetValue(pair.Key, out FieldInfo field))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, pair.Key, "the exact worker backing field is missing"));
                    continue;
                }
                if (!field.IsPrivate || field.IsStatic || !field.IsInitOnly ||
                    !string.Equals(TypeSignature(field.FieldType), pair.Value, StringComparison.Ordinal))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, pair.Key, "worker backing-field name, visibility, readonly status or CLR type changed"));
            }
            foreach (KeyValuePair<string, FieldInfo> pair in physical)
                if (!expectedPhysical.ContainsKey(pair.Key))
                    diagnostics.Add(Diagnostic(payloadId, pair.Key,
                        "worker registry record has an unclassified physical field"));

            if (IsSnapshotPayload(payloadId)) ValidateEntryAccessor(payloadId, recordType, diagnostics);
            return diagnostics.ToArray();
        }

        internal static bool IsExactLogicalField(string payloadId, string fieldName) =>
            FieldsFor(payloadId)?.ContainsKey(fieldName ?? string.Empty) == true;

        private static void ValidateEntryAccessor(string payloadId, Type recordType,
            List<StateFieldDiagnostic> diagnostics)
        {
            MethodInfo[] methods = recordType.GetMethods(DeclaredInstance);
            MethodInfo[] accessors = Array.FindAll(methods, method => method.Name == "GetEntry");
            if (accessors.Length != 1 || accessors[0].IsStatic || !accessors[0].IsPublic ||
                accessors[0].ReturnType.FullName != "GraveyardKeeperCoop.Multiplayer.WorkerRegistryEntry" ||
                accessors[0].GetParameters().Length != 1 || accessors[0].GetParameters()[0].ParameterType != typeof(int))
                diagnostics.Add(Diagnostic(payloadId, "GetEntry",
                    "the exact public GetEntry(int) accessor to immutable worker entries is required"));
            foreach (MethodInfo method in methods)
                if (!method.IsSpecialName && method.Name != "GetEntry")
                    diagnostics.Add(Diagnostic(payloadId, method.Name,
                        "WorkerRegistrySnapshot has an unclassified declared method"));
        }

        private static Dictionary<string, FieldSpec> BuildEntryFields()
        {
            const string sync = "Multiplayer/World/WorkerSync.cs";
            const string codec = "Multiplayer/World/WorkerRegistryCodec.cs";
            return new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["Id"] = Campaign("System.String", "worker.id,", "writer.Write(idBytes);", "worker.id = entry.Id;", sync, codec, sync),
                ["WorkerUniqueId"] = Campaign("System.Int64", "worker.worker_unique_id,", "writer.Write(entry.WorkerUniqueId);", "worker.worker_unique_id = entry.WorkerUniqueId;", sync, codec, sync),
                ["ForceK"] = Campaign("System.Boolean", "GetWorkerForceK(worker),", "writer.Write(entry.ForceK ? (byte)1 : (byte)0);", "worker.ForcingWorkerK(entry.ForceK, entry.ForcedK);", sync, codec, sync),
                ["ForcedK"] = Campaign("System.Single", "candidate.rawForcedK[i],", "writer.Write(entry.ForcedK);", "worker.ForcingWorkerK(entry.ForceK, entry.ForcedK);", sync, codec, sync),
                ["WgoUniqueId"] = Campaign("System.Int64", "long wgoUniqueId = GetWorkerWgoUniqueId(worker);", "writer.Write(entry.WgoUniqueId);", "WgoUniqueIdField.SetValue(worker, entry.WgoUniqueId);", sync, codec, sync),
                ["JoinStateKnown"] = Campaign("System.Boolean", "bool joinKnown = TryReadJoinState(wgoUniqueId, out bool active, out long linkedBench);", "writer.Write(JoinFlags(entry));", "ZombieWorkerNoticeReceiver.QueueJoinStates(snapshot);", sync, codec, sync),
                ["Active"] = Campaign("System.Boolean", "bool joinKnown = TryReadJoinState(wgoUniqueId, out bool active, out long linkedBench);", "writer.Write(JoinFlags(entry));", "ZombieWorkerNoticeReceiver.QueueJoinStates(snapshot);", sync, codec, sync),
                ["LinkedWorkbenchUniqueId"] = Campaign("System.Int64", "linkedWorkbenchUniqueId = bench == null ? 0L : bench.unique_id;", "writer.Write(entry.LinkedWorkbenchUniqueId);", "ZombieWorkerNoticeReceiver.QueueJoinStates(snapshot);", sync, codec, sync)
            };
        }

        private static Dictionary<string, FieldSpec> BuildSnapshotFields()
        {
            const string codec = "Multiplayer/World/WorkerRegistryCodec.cs";
            const string sync = "Multiplayer/World/WorkerSync.cs";
            var fields = new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["LobbyId"] = Framing("System.UInt64", "LobbyId = lobbyId;", "writer.Write(lobby);"),
                ["HostSteamId"] = Framing("System.UInt64", "HostSteamId = hostSteamId;", "writer.Write(host);"),
                ["Epoch"] = Framing("System.UInt64", "Epoch = epoch;", "writer.Write(epoch);"),
                ["Sequence"] = Framing("System.UInt64", "Sequence = sequence;", "writer.Write(sequence);"),
                ["LastUniqueId"] = Campaign("System.Int64", "LastUniqueId = lastUniqueId;", "writer.Write(lastId);", "LastUniqueIdField.SetValue(replacement, snapshot.LastUniqueId);", codec, codec, sync),
                ["Count"] = DerivedCount("System.Int32", "public int Count => entries.Length;", "writer.Write((ushort)count);"),
                ["Entries"] = new FieldSpec("GraveyardKeeperCoop.Multiplayer.WorkerRegistryEntry[]",
                    StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                    StateFieldDisposition.RecurseIntoChildren, "entries[index] = source[index];", codec,
                    "writer.Write(entry.WorkerUniqueId);", codec, string.Empty, string.Empty)
            };
            return fields;
        }

        private static FieldSpec Framing(string typeName, string capture, string codec) =>
            new FieldSpec(typeName, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                StateFieldDisposition.ConsumeAsFraming, capture, "Multiplayer/World/WorkerRegistryCodec.cs",
                codec, "Multiplayer/World/WorkerRegistryCodec.cs", string.Empty, string.Empty);

        private static FieldSpec DerivedCount(string typeName, string capture, string codec) =>
            new FieldSpec(typeName, StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                StateFieldDisposition.RecomputeLocally, capture, "Multiplayer/World/WorkerRegistryCodec.cs",
                codec, "Multiplayer/World/WorkerRegistryCodec.cs", string.Empty, string.Empty);

        private static FieldSpec Campaign(string typeName, string capture, string codec,
            string install, string captureFile, string codecFile, string installFile) =>
            new FieldSpec(typeName, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                StateFieldDisposition.InstallAuthoritative, capture, captureFile, codec, codecFile,
                install, installFile);

        private static Dictionary<string, FieldSpec> FieldsFor(string payloadId) =>
            IsEntryPayload(payloadId) ? EntryFields : IsSnapshotPayload(payloadId) ? SnapshotFields : null;

        private static Dictionary<string, string> LogicalPropertiesFor(string payloadId) =>
            IsEntryPayload(payloadId) ? EntryProperties : IsSnapshotPayload(payloadId) ? SnapshotProperties : null;

        private static Dictionary<string, string> PhysicalFieldsFor(string payloadId) =>
            IsEntryPayload(payloadId) ? EntryPhysical : IsSnapshotPayload(payloadId) ? SnapshotPhysical : null;

        private static string[] LogicalFieldsFor(string payloadId) => IsEntryPayload(payloadId)
            ? new[] { "Id", "WorkerUniqueId", "ForceK", "ForcedK", "WgoUniqueId", "JoinStateKnown", "Active", "LinkedWorkbenchUniqueId" }
            : IsSnapshotPayload(payloadId)
                ? new[] { "LobbyId", "HostSteamId", "Epoch", "Sequence", "LastUniqueId", "Count", "Entries" }
                : Array.Empty<string>();

        private static string LogicalTypeFor(string payloadId, string fieldName)
        {
            if (IsEntryPayload(payloadId))
                return EntryProperties.TryGetValue(fieldName, out string entryType) ? entryType : string.Empty;
            if (fieldName == "Entries") return "GraveyardKeeperCoop.Multiplayer.WorkerRegistryEntry[]";
            return SnapshotProperties.TryGetValue(fieldName, out string snapshotType) ? snapshotType : string.Empty;
        }

        private static bool IsEntryPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.WorkerRegistryEntryPayloadId, StringComparison.OrdinalIgnoreCase);

        private static bool IsSnapshotPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.WorkerRegistrySnapshotPayloadId, StringComparison.OrdinalIgnoreCase);

        private static StateFieldDiagnostic Diagnostic(string payload, string field, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch, payload, field, message);

        private static string TypeSignature(Type type)
        {
            if (type.IsArray) return TypeSignature(type.GetElementType()) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
            return type.FullName ?? type.Name;
        }
    }
}
