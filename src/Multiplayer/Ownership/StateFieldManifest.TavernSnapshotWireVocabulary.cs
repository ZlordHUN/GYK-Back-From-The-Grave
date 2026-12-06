using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent field and CLR-shape vocabulary for the current tavern
    /// snapshot tail. Sequence is session framing; engine and lock values are
    /// host-authoritative shared campaign state. This does not certify native
    /// callback atomicity, a wire epoch, or delivery.
    /// </summary>
    internal static class TavernSnapshotWireProtocolVocabulary
    {
        private const BindingFlags DeclaredInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags AllInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic;
        private const string SnapshotFile = "Multiplayer/Progression/TavernSnapshotState.cs";
        private const string CodecFile = "Multiplayer/Progression/DLCSync.cs";
        private const string Namespace = "GraveyardKeeperCoop.Multiplayer";

        private sealed class FieldSpec
        {
            internal FieldSpec(string typeName, StateOwnershipKind owner, StateFieldLane lane,
                StateFieldDisposition disposition, string capture, string codec, string install,
                string nativePayload = null, string nativeField = null)
            {
                TypeName = typeName; Owner = owner; Lane = lane; Disposition = disposition;
                Capture = capture; Codec = codec; Install = install;
                NativePayload = nativePayload; NativeField = nativeField;
            }

            internal string TypeName { get; }
            internal StateOwnershipKind Owner { get; }
            internal StateFieldLane Lane { get; }
            internal StateFieldDisposition Disposition { get; }
            internal string Capture { get; }
            internal string Codec { get; }
            internal string Install { get; }
            internal string NativePayload { get; }
            internal string NativeField { get; }
        }

        private static readonly Dictionary<string, FieldSpec> SnapshotFields = BuildSnapshotFields();
        private static readonly Dictionary<string, FieldSpec> LockFields = BuildLockFields();
        private static readonly Dictionary<string, string> SnapshotProperties = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Sequence"] = "System.UInt32", ["TemporarilyRemoved"] = "System.Boolean",
            ["PointCount"] = "System.Int32", ["VisitorCount"] = "System.Int32", ["LockCount"] = "System.Int32"
        };
        private static readonly Dictionary<string, string> SnapshotPhysical = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["<Sequence>k__BackingField"] = "System.UInt32",
            ["<TemporarilyRemoved>k__BackingField"] = "System.Boolean",
            ["points"] = "System.Int32[]", ["visitors"] = "System.Int64[]",
            ["locks"] = Namespace + ".TavernEngineSnapshot+LockEntry[]"
        };
        private static readonly Dictionary<string, string> LockPhysical = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Number"] = "System.Int32", ["Owner"] = "System.Int64"
        };
        private static readonly Assembly RecordAssembly = typeof(TavernSnapshotWireProtocolVocabulary).Assembly;
        private static readonly Type SnapshotType = RecordAssembly.GetType(Namespace + ".TavernEngineSnapshot", false);
        private static readonly Type LockType = SnapshotType?.GetNestedType("LockEntry", BindingFlags.Public | BindingFlags.NonPublic);

        internal static bool IsPayload(string payloadId) => IsSnapshotPayload(payloadId) || IsLockPayload(payloadId);

        internal static bool IsExactLogicalField(string payloadId, string fieldName) =>
            FieldsFor(payloadId)?.ContainsKey(fieldName ?? string.Empty) == true;

        internal static bool EnsureAllCoverage() => SnapshotType != null && LockType != null &&
            ReferenceEquals(LockType.DeclaringType, SnapshotType) &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.TavernEngineSnapshotPayloadId, SnapshotType) &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.TavernLockEntryPayloadId, LockType);

        internal static string[] GetExpectedPhysicalFields(string payloadId)
        {
            Dictionary<string, string> fields = PhysicalFieldsFor(payloadId);
            if (fields == null) return Array.Empty<string>();
            var result = new List<string>(fields.Keys);
            result.Sort(StringComparer.Ordinal);
            return result.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateManifest(string payloadId, IList<StateFieldRule> rules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            Dictionary<string, FieldSpec> expected = FieldsFor(payloadId);
            if (expected == null) return diagnostics.ToArray();
            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            if (rules != null)
            {
                for (int i = 0; i < rules.Count; i++)
                {
                    StateFieldRule rule = rules[i];
                    if (rule == null || string.IsNullOrEmpty(rule.FieldName)) continue;
                    if (actual.ContainsKey(rule.FieldName))
                        diagnostics.Add(Diagnostic(payloadId, rule.FieldName,
                            "tavern snapshot logical member is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }
            }

            foreach (KeyValuePair<string, FieldSpec> pair in expected)
            {
                if (!actual.TryGetValue(pair.Key, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, pair.Key, "the pinned tavern snapshot record requires this exact logical member"));
                    continue;
                }
                FieldSpec spec = pair.Value;
                string installFile = string.IsNullOrEmpty(spec.Install) ? string.Empty : SnapshotFile;
                if (rule.Ownership != spec.Owner || rule.Lane != spec.Lane ||
                    rule.Disposition != spec.Disposition || !rule.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.TavernSnapshotWireField ||
                    !string.Equals(rule.AnchorName, pair.Key, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureToken, spec.Capture, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecToken, spec.Codec, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallToken, spec.Install, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureFile, SnapshotFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecFile, CodecFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallFile, installFile, StringComparison.Ordinal) ||
                    !string.IsNullOrEmpty(rule.SerializationCondition))
                    diagnostics.Add(Diagnostic(payloadId, pair.Key,
                        "owner, lane, disposition, source roles, serialization or exact tavern field mapping differs from the pinned vocabulary"));
                if (!string.IsNullOrEmpty(spec.NativePayload))
                    diagnostics.AddRange(ValidateNativeMapping(payloadId, pair.Key,
                        StateFieldManifest.GetRules(spec.NativePayload)));
                actual.Remove(pair.Key);
            }
            foreach (KeyValuePair<string, StateFieldRule> unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key,
                    "logical member is outside the pinned tavern snapshot vocabulary"));
            return diagnostics.ToArray();
        }

        /// <summary>Corroborates a wire field against its independent native campaign-field rule.</summary>
        internal static StateFieldDiagnostic[] ValidateNativeMapping(string payloadId, string fieldName,
            IList<StateFieldRule> nativeRules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            FieldSpec spec = null;
            Dictionary<string, FieldSpec> fields = FieldsFor(payloadId);
            if (fields != null) fields.TryGetValue(fieldName ?? string.Empty, out spec);
            if (spec == null || string.IsNullOrEmpty(spec.NativePayload))
            {
                diagnostics.Add(Diagnostic(payloadId, fieldName ?? string.Empty,
                    "field has no pinned native tavern member correlation"));
                return diagnostics.ToArray();
            }

            StateFieldRule matched = null;
            if (nativeRules != null)
            {
                for (int i = 0; i < nativeRules.Count; i++)
                {
                    StateFieldRule candidate = nativeRules[i];
                    if (candidate == null || !string.Equals(candidate.FieldName, spec.NativeField, StringComparison.Ordinal)) continue;
                    if (matched != null)
                    {
                        diagnostics.Add(Diagnostic(payloadId, fieldName,
                            "native tavern member mapping is duplicated"));
                        return diagnostics.ToArray();
                    }
                    matched = candidate;
                }
            }
            if (matched == null || matched.Ownership != StateOwnershipKind.Campaign ||
                matched.Lane != StateFieldLane.SharedCampaign ||
                matched.Disposition != StateFieldDisposition.InstallAuthoritative || !matched.Serialized ||
                matched.AnchorKind != StateFieldAnchor.RecordMember ||
                !string.Equals(matched.AnchorName, spec.NativeField, StringComparison.Ordinal))
                diagnostics.Add(Diagnostic(payloadId, fieldName,
                    "wire field no longer maps to the exact host-authoritative shared native tavern member " +
                    spec.NativePayload + "." + spec.NativeField));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            Dictionary<string, FieldSpec> fieldSpecs = FieldsFor(payloadId);
            if (fieldSpecs == null) return diagnostics.ToArray();
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, string.Empty, "the tavern snapshot wire-record type is unavailable"));
                return diagnostics.ToArray();
            }

            bool snapshot = IsSnapshotPayload(payloadId);
            string expectedName = snapshot ? "TavernEngineSnapshot" : "LockEntry";
            if (recordType.Name != expectedName || recordType.Namespace != Namespace)
                diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                    "runtime type is not the exact tavern snapshot record named by this payload"));
            if (snapshot)
            {
                if (!recordType.IsNotPublic || !recordType.IsSealed || recordType.BaseType != typeof(object))
                    diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                        "the tavern root must be an internal sealed class directly based on object"));
            }
            else if (!recordType.IsNestedPrivate || !recordType.IsValueType || !recordType.IsSealed ||
                recordType.DeclaringType == null || recordType.DeclaringType.Name != "TavernEngineSnapshot" ||
                recordType.DeclaringType.Namespace != Namespace)
                diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                    "lock entries must be the exact private mutable nested value type"));

            Dictionary<string, string> physicalExpected = PhysicalFieldsFor(payloadId);
            foreach (KeyValuePair<string, FieldSpec> spec in fieldSpecs)
            {
                string declaredType = string.Empty;
                if (snapshot && SnapshotProperties.TryGetValue(spec.Key, out string propertyType))
                    declaredType = propertyType;
                else if (physicalExpected.TryGetValue(spec.Key, out string physicalType))
                    declaredType = physicalType;
                if (!string.Equals(spec.Value.TypeName, declaredType, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payloadId, spec.Key,
                        "tavern mapping-table CLR type differs from its independent exact property or field shape"));
            }

            Dictionary<string, string> propertiesExpected = snapshot ? SnapshotProperties :
                new Dictionary<string, string>(StringComparer.Ordinal);
            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(AllInstance))
            {
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(Diagnostic(payloadId, property.Name,
                        "tavern record declares a duplicate logical property"));
                else properties.Add(property.Name, property);
            }
            foreach (KeyValuePair<string, string> pair in propertiesExpected)
            {
                if (!properties.TryGetValue(pair.Key, out PropertyInfo property))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, pair.Key, "the pinned tavern snapshot logical property is missing"));
                    continue;
                }
                if (!string.Equals(TypeSignature(property.PropertyType), pair.Value, StringComparison.Ordinal) ||
                    property.GetIndexParameters().Length != 0 || property.GetMethod == null ||
                    !property.GetMethod.IsAssembly || property.GetMethod.IsStatic || property.SetMethod != null)
                    diagnostics.Add(Diagnostic(payloadId, pair.Key,
                        "tavern logical property type or getter-only internal shape changed"));
            }
            foreach (KeyValuePair<string, PropertyInfo> property in properties)
                if (!propertiesExpected.ContainsKey(property.Key))
                    diagnostics.Add(Diagnostic(payloadId, property.Key,
                        "tavern record has an unclassified logical property"));

            var physical = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type current = recordType; current != null && current != typeof(object) && current != typeof(ValueType);
                current = current.BaseType)
            {
                foreach (FieldInfo field in current.GetFields(DeclaredInstance))
                {
                    if (physical.ContainsKey(field.Name))
                        diagnostics.Add(Diagnostic(payloadId, field.Name,
                            "tavern record shadows an inherited or declared field"));
                    else physical.Add(field.Name, field);
                }
            }
            foreach (KeyValuePair<string, string> pair in physicalExpected)
            {
                if (!physical.TryGetValue(pair.Key, out FieldInfo field))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, pair.Key, "the exact tavern physical field is missing"));
                    continue;
                }
                bool rootShape = snapshot && field.IsPrivate && field.IsInitOnly;
                bool nestedShape = !snapshot && field.IsAssembly && !field.IsInitOnly;
                if (field.IsStatic || !(rootShape || nestedShape) ||
                    !string.Equals(TypeSignature(field.FieldType), pair.Value, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payloadId, pair.Key,
                        "tavern physical field visibility, mutability or CLR type changed"));
            }
            foreach (KeyValuePair<string, FieldInfo> field in physical)
                if (!physicalExpected.ContainsKey(field.Key))
                    diagnostics.Add(Diagnostic(payloadId, field.Key,
                        "tavern record has an unclassified physical field"));

            if (snapshot) ValidateSnapshotConstructor(payloadId, recordType, diagnostics);
            else if (recordType.GetConstructors(DeclaredInstance).Length != 0)
                diagnostics.Add(Diagnostic(payloadId, ".ctor",
                    "mutable tavern lock entries must not add an explicit constructor"));
            return diagnostics.ToArray();
        }

        private static void ValidateSnapshotConstructor(string payloadId, Type recordType,
            List<StateFieldDiagnostic> diagnostics)
        {
            Type lockType = recordType.GetNestedType("LockEntry", BindingFlags.Public | BindingFlags.NonPublic);
            Type[] expected = { typeof(uint), typeof(bool), typeof(int[]), typeof(long[]), lockType?.MakeArrayType() };
            ConstructorInfo[] constructors = recordType.GetConstructors(DeclaredInstance);
            if (constructors.Length != 1 || !constructors[0].IsPrivate ||
                !TypesEqual(constructors[0].GetParameters(), expected))
                diagnostics.Add(Diagnostic(payloadId, ".ctor",
                    "tavern root requires its exact private five-parameter constructor and no alternate constructor"));
        }

        private static bool TypesEqual(ParameterInfo[] actual, Type[] expected)
        {
            if (actual == null || expected == null || actual.Length != expected.Length) return false;
            for (int i = 0; i < actual.Length; i++)
                if (expected[i] == null || actual[i].ParameterType != expected[i]) return false;
            return true;
        }

        private static Dictionary<string, FieldSpec> BuildSnapshotFields() => new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
        {
            ["Sequence"] = Framing("System.UInt32", "Sequence = sequence;", "bw.Write(sequence);"),
            ["TemporarilyRemoved"] = Campaign("System.Boolean", "TemporarilyRemoved = removed;",
                "bw.Write(engine.visitors_temporarily_removed);", "engine.visitors_temporarily_removed = snapshot.TemporarilyRemoved;",
                StateFieldManifest.TavernRecordPayloadId, "visitors_temporarily_removed"),
            ["PointCount"] = Derived("System.Int32", "internal int PointCount => points.Length;", "bw.Write((ushort)pointCount);"),
            ["VisitorCount"] = Derived("System.Int32", "internal int VisitorCount => visitors.Length;", "bw.Write((ushort)visitorCount);"),
            ["LockCount"] = Derived("System.Int32", "internal int LockCount => locks.Length;", "bw.Write((ushort)lockCount);"),
            ["points"] = Campaign("System.Int32[]", "this.points = points;", "bw.Write(availPoints[i]);",
                "Points.SetValue(engine, prepared.PointsList);", StateFieldManifest.TavernRecordPayloadId, "available_idle_points"),
            ["visitors"] = Campaign("System.Int64[]", "this.visitors = visitors;", "bw.Write(visitorIds[i]);",
                "VisitorIds.SetValue(engine, prepared.VisitorList);", StateFieldManifest.TavernRecordPayloadId, "visitors_unique_ids"),
            ["locks"] = Split("GraveyardKeeperCoop.Multiplayer.TavernEngineSnapshot+LockEntry[]",
                "this.locks = locks;", "int lockCount = BoundedCount(engine.locks, MaxLockEntries, \"tavern locks\");",
                StateFieldManifest.TavernRecordPayloadId, "locks")
        };

        private static Dictionary<string, FieldSpec> BuildLockFields() => new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
        {
            ["Number"] = Campaign("System.Int32", "new LockEntry { Number = reader.ReadInt32(), Owner = reader.ReadInt64() }",
                "bw.Write(loc.num);", "new PlayersTavernEngine.GDPointLock { num = locks[i].Number, locker_unique_id = locks[i].Owner }",
                StateFieldManifest.TavernLockRecordPayloadId, "num"),
            ["Owner"] = Campaign("System.Int64", "new LockEntry { Number = reader.ReadInt32(), Owner = reader.ReadInt64() }",
                "bw.Write(loc.locker_unique_id);", "new PlayersTavernEngine.GDPointLock { num = locks[i].Number, locker_unique_id = locks[i].Owner }",
                StateFieldManifest.TavernLockRecordPayloadId, "locker_unique_id")
        };

        private static FieldSpec Framing(string type, string capture, string codec) => new FieldSpec(type,
            StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming,
            capture, codec, string.Empty);

        private static FieldSpec Derived(string type, string capture, string codec) => new FieldSpec(type,
            StateOwnershipKind.Derived, StateFieldLane.LocalDerived, StateFieldDisposition.RecomputeLocally,
            capture, codec, string.Empty);

        private static FieldSpec Campaign(string type, string capture, string codec, string install,
            string nativePayload, string nativeField) => new FieldSpec(type,
            StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
            capture, codec, install, nativePayload, nativeField);

        private static FieldSpec Split(string type, string capture, string codec,
            string nativePayload, string nativeField) => new FieldSpec(type,
            StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign, StateFieldDisposition.RecurseIntoChildren,
            capture, codec, string.Empty, nativePayload, nativeField);

        private static Dictionary<string, FieldSpec> FieldsFor(string payloadId) => IsSnapshotPayload(payloadId)
            ? SnapshotFields : IsLockPayload(payloadId) ? LockFields : null;

        private static Dictionary<string, string> PhysicalFieldsFor(string payloadId) => IsSnapshotPayload(payloadId)
            ? SnapshotPhysical : IsLockPayload(payloadId) ? LockPhysical : null;

        private static bool IsSnapshotPayload(string payloadId) => string.Equals(payloadId?.Trim(),
            StateFieldManifest.TavernEngineSnapshotPayloadId, StringComparison.OrdinalIgnoreCase);

        private static bool IsLockPayload(string payloadId) => string.Equals(payloadId?.Trim(),
            StateFieldManifest.TavernLockEntryPayloadId, StringComparison.OrdinalIgnoreCase);

        private static StateFieldDiagnostic Diagnostic(string payload, string field, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch, payload, field, message);

        private static string TypeSignature(Type type)
        {
            if (type == null) return string.Empty;
            if (type.IsArray)
            {
                Type element = type.GetElementType();
                if (type.GetArrayRank() == 1)
                    return TypeSignature(element) + (type == element.MakeArrayType() ? "[]" : "[*]");
                return TypeSignature(element) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
            }
            return type.FullName ?? type.Name;
        }
    }
}
