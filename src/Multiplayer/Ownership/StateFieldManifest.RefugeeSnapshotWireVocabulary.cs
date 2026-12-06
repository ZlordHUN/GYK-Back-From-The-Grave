using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent field and CLR-shape vocabulary for the current refugee-camp
    /// snapshot tail. The sequence is session framing; camp values and nested
    /// identities are host-authoritative shared campaign state. It does not
    /// certify native callback atomicity, world generation, or delivery.
    /// </summary>
    internal static class RefugeeSnapshotWireProtocolVocabulary
    {
        private const BindingFlags DeclaredInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags AllInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic;
        private const string SnapshotFile = "Multiplayer/Progression/RefugeeSnapshotState.cs";
        private const string CodecFile = "Multiplayer/Progression/DLCSync.cs";
        private const string Namespace = "GraveyardKeeperCoop.Multiplayer";

        private sealed class FieldSpec
        {
            internal FieldSpec(string typeName, StateOwnershipKind owner, StateFieldLane lane,
                StateFieldDisposition disposition, string capture, string codec, string install,
                string nativePayload = null, string nativeField = null)
            {
                TypeName = typeName;
                Owner = owner;
                Lane = lane;
                Disposition = disposition;
                Capture = capture;
                Codec = codec;
                Install = install;
                NativePayload = nativePayload;
                NativeField = nativeField;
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
        private static readonly Dictionary<string, FieldSpec> ActiveFields = BuildActiveFields();
        private static readonly Dictionary<string, FieldSpec> InfoFields = BuildInfoFields();
        private static readonly Dictionary<string, string> SnapshotProperties = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Sequence"] = "System.UInt32", ["IsCampLiving"] = "System.Boolean",
            ["CampWasStarted"] = "System.Boolean", ["ActiveCount"] = "System.Int32",
            ["SpawnedCount"] = "System.Int32", ["QueuedCount"] = "System.Int32"
        };
        private static readonly Dictionary<string, string> SnapshotPhysical = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["<Sequence>k__BackingField"] = "System.UInt32",
            ["<IsCampLiving>k__BackingField"] = "System.Boolean",
            ["<CampWasStarted>k__BackingField"] = "System.Boolean",
            ["active"] = Namespace + ".RefugeeCampSnapshot+ActiveEntry[]",
            ["spawned"] = Namespace + ".RefugeeCampSnapshot+InfoEntry[]",
            ["queued"] = Namespace + ".RefugeeCampSnapshot+InfoEntry[]",
            ["music"] = "DLCRefugees.RefugeeCampMusic",
            ["alarich"] = "DLCRefugees.RefugeeCampMusicAlarich"
        };
        private static readonly Dictionary<string, string> ActivePhysical = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Id"] = "System.Int64", ["Home"] = "System.String"
        };
        private static readonly Dictionary<string, string> InfoPhysical = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Id"] = "System.String", ["Tag"] = "System.String"
        };
        private static readonly Assembly RecordAssembly = typeof(RefugeeSnapshotWireProtocolVocabulary).Assembly;
        private static readonly Type SnapshotType = RecordAssembly.GetType(Namespace + ".RefugeeCampSnapshot", false);
        private static readonly Type ActiveType = SnapshotType?.GetNestedType("ActiveEntry", BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly Type InfoType = SnapshotType?.GetNestedType("InfoEntry", BindingFlags.Public | BindingFlags.NonPublic);

        internal static bool IsPayload(string payloadId) =>
            IsSnapshotPayload(payloadId) || IsActivePayload(payloadId) || IsInfoPayload(payloadId);

        internal static bool IsExactLogicalField(string payloadId, string fieldName) =>
            FieldsFor(payloadId)?.ContainsKey(fieldName ?? string.Empty) == true;

        internal static bool EnsureAllCoverage() => SnapshotType != null && ActiveType != null && InfoType != null &&
            ReferenceEquals(ActiveType.DeclaringType, SnapshotType) && ReferenceEquals(InfoType.DeclaringType, SnapshotType) &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.RefugeeCampSnapshotPayloadId, SnapshotType) &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.RefugeeActiveEntryPayloadId, ActiveType) &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.RefugeeInfoEntryPayloadId, InfoType);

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
                            "refugee snapshot logical member is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }
            }

            foreach (KeyValuePair<string, FieldSpec> pair in expected)
            {
                if (!actual.TryGetValue(pair.Key, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, pair.Key, "the pinned refugee snapshot record requires this exact logical member"));
                    continue;
                }
                FieldSpec spec = pair.Value;
                if (rule.Ownership != spec.Owner || rule.Lane != spec.Lane ||
                    rule.Disposition != spec.Disposition || !rule.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.RefugeeSnapshotWireField ||
                    !string.Equals(rule.AnchorName, pair.Key, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureToken, spec.Capture, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecToken, spec.Codec, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallToken, spec.Install, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureFile, SnapshotFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecFile, CodecFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallFile, string.IsNullOrEmpty(spec.Install) ? string.Empty : SnapshotFile,
                        StringComparison.Ordinal) ||
                    !string.IsNullOrEmpty(rule.SerializationCondition))
                    diagnostics.Add(Diagnostic(payloadId, pair.Key,
                        "owner, lane, disposition, source roles, serialization or exact refugee field mapping differs from the pinned vocabulary"));
                if (!string.IsNullOrEmpty(spec.NativePayload))
                    diagnostics.AddRange(ValidateNativeMapping(payloadId, pair.Key,
                        StateFieldManifest.GetRules(spec.NativePayload)));
                actual.Remove(pair.Key);
            }
            foreach (KeyValuePair<string, StateFieldRule> unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key,
                    "logical member is outside the pinned refugee snapshot vocabulary"));
            return diagnostics.ToArray();
        }

        /// <summary>
        /// Rechecks the exact wire-to-native member correlation against the
        /// separately declared DLC record vocabulary. A supplied changed native
        /// rule list is rejected rather than used to redefine the wire owner.
        /// </summary>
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
                    "field has no pinned native refugee member correlation"));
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
                            "native refugee member mapping is duplicated"));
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
                    "wire field no longer maps to the exact host-authoritative shared native refugee member " +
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
                    payloadId, string.Empty, "the refugee snapshot wire-record type is unavailable"));
                return diagnostics.ToArray();
            }

            bool snapshot = IsSnapshotPayload(payloadId);
            string expectedName = snapshot ? "RefugeeCampSnapshot" :
                IsActivePayload(payloadId) ? "ActiveEntry" : "InfoEntry";
            if (recordType.Name != expectedName || recordType.Namespace != Namespace)
                diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                    "runtime type is not the exact refugee snapshot record named by this payload"));
            if (snapshot)
            {
                if (!recordType.IsNotPublic || !recordType.IsSealed || recordType.BaseType != typeof(object))
                    diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                        "the refugee root must be an internal sealed class directly based on object"));
            }
            else if (!recordType.IsNestedPrivate || !recordType.IsValueType ||
                !recordType.IsSealed || recordType.DeclaringType == null ||
                recordType.DeclaringType.Name != "RefugeeCampSnapshot" ||
                recordType.DeclaringType.Namespace != Namespace)
                diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                    "refugee entry records must be the exact private mutable nested value types"));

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
                        "refugee mapping-table CLR type differs from its independent exact property or field shape"));
            }

            Dictionary<string, string> propertiesExpected = snapshot ? SnapshotProperties :
                new Dictionary<string, string>(StringComparer.Ordinal);
            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(AllInstance))
            {
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(Diagnostic(payloadId, property.Name,
                        "refugee record declares a duplicate logical property"));
                else properties.Add(property.Name, property);
            }
            foreach (KeyValuePair<string, string> pair in propertiesExpected)
            {
                if (!properties.TryGetValue(pair.Key, out PropertyInfo property))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, pair.Key, "the pinned refugee snapshot logical property is missing"));
                    continue;
                }
                if (!string.Equals(TypeSignature(property.PropertyType), pair.Value, StringComparison.Ordinal) ||
                    property.GetIndexParameters().Length != 0 || property.GetMethod == null ||
                    !property.GetMethod.IsAssembly || property.GetMethod.IsStatic || property.SetMethod != null)
                    diagnostics.Add(Diagnostic(payloadId, pair.Key,
                        "refugee logical property type or getter-only internal shape changed"));
            }
            foreach (KeyValuePair<string, PropertyInfo> property in properties)
                if (!propertiesExpected.ContainsKey(property.Key))
                    diagnostics.Add(Diagnostic(payloadId, property.Key,
                        "refugee record has an unclassified logical property"));

            var physical = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type current = recordType; current != null && current != typeof(object) && current != typeof(ValueType);
                current = current.BaseType)
            {
                foreach (FieldInfo field in current.GetFields(DeclaredInstance))
                {
                    if (physical.ContainsKey(field.Name))
                        diagnostics.Add(Diagnostic(payloadId, field.Name,
                            "refugee record shadows an inherited or declared field"));
                    else physical.Add(field.Name, field);
                }
            }
            foreach (KeyValuePair<string, string> pair in physicalExpected)
            {
                if (!physical.TryGetValue(pair.Key, out FieldInfo field))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, pair.Key, "the exact refugee physical field is missing"));
                    continue;
                }
                bool rootShape = snapshot && field.IsPrivate && field.IsInitOnly;
                bool nestedShape = !snapshot && field.IsAssembly && !field.IsInitOnly;
                if (field.IsStatic || !(rootShape || nestedShape) ||
                    !string.Equals(TypeSignature(field.FieldType), pair.Value, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payloadId, pair.Key,
                        "refugee physical field visibility, mutability or CLR type changed"));
            }
            foreach (KeyValuePair<string, FieldInfo> field in physical)
                if (!physicalExpected.ContainsKey(field.Key))
                    diagnostics.Add(Diagnostic(payloadId, field.Key,
                        "refugee record has an unclassified physical field"));

            if (snapshot) ValidateSnapshotConstructor(payloadId, recordType, diagnostics);
            return diagnostics.ToArray();
        }

        private static void ValidateSnapshotConstructor(string payloadId, Type recordType,
            List<StateFieldDiagnostic> diagnostics)
        {
            ConstructorInfo[] constructors = recordType.GetConstructors(DeclaredInstance);
            Type active = recordType.GetNestedType("ActiveEntry", BindingFlags.Public | BindingFlags.NonPublic);
            Type info = recordType.GetNestedType("InfoEntry", BindingFlags.Public | BindingFlags.NonPublic);
            Type[] expected = { typeof(uint), typeof(bool), typeof(bool), typeof(byte), typeof(byte),
                active?.MakeArrayType(), info?.MakeArrayType(), info?.MakeArrayType() };
            if (constructors.Length != 1 || !constructors[0].IsPrivate ||
                !TypesEqual(constructors[0].GetParameters(), expected))
                diagnostics.Add(Diagnostic(payloadId, ".ctor",
                    "refugee root requires its exact private eight-parameter constructor and no alternate constructor"));
        }

        private static bool TypesEqual(ParameterInfo[] actual, Type[] expected)
        {
            if (actual == null || expected == null || actual.Length != expected.Length) return false;
            for (int i = 0; i < actual.Length; i++)
                if (expected[i] == null || actual[i].ParameterType != expected[i]) return false;
            return true;
        }

        private static Dictionary<string, FieldSpec> BuildSnapshotFields()
        {
            return new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["Sequence"] = Framing("System.UInt32", "Sequence = sequence;", "bw.Write(sequence);"),
                ["IsCampLiving"] = Campaign("System.Boolean", "IsCampLiving = living;", "bw.Write(data.is_camp_living);",
                    "data.is_camp_living = snapshot.IsCampLiving;", StateFieldManifest.RefugeeCampRecordPayloadId, "is_camp_living"),
                ["CampWasStarted"] = Campaign("System.Boolean", "CampWasStarted = started;", "bw.Write(data.camp_was_started_at_once);",
                    "data.camp_was_started_at_once = snapshot.CampWasStarted;", StateFieldManifest.RefugeeCampRecordPayloadId, "camp_was_started_at_once"),
                ["ActiveCount"] = Derived("System.Int32", "internal int ActiveCount => active.Length;", "bw.Write((ushort)activeCount);"),
                ["SpawnedCount"] = Derived("System.Int32", "internal int SpawnedCount => spawned.Length;", "bw.Write((ushort)spawnedCount);"),
                ["QueuedCount"] = Derived("System.Int32", "internal int QueuedCount => queued.Length;", "bw.Write((ushort)toSpawnCount);"),
                ["active"] = Split("GraveyardKeeperCoop.Multiplayer.RefugeeCampSnapshot+ActiveEntry[]",
                    "this.active = active;", "int activeCount = BoundedCount(data.active_refugee_list, MaxRefugeeEntries, \"active refugees\");",
                    StateFieldManifest.RefugeeCampRecordPayloadId, "active_refugee_list"),
                ["spawned"] = Split("GraveyardKeeperCoop.Multiplayer.RefugeeCampSnapshot+InfoEntry[]",
                    "this.spawned = spawned;", "int spawnedCount = BoundedCount(data.refugee_already_spawned_list, MaxRefugeeEntries, \"spawned refugees\");",
                    StateFieldManifest.RefugeeCampRecordPayloadId, "refugee_already_spawned_list"),
                ["queued"] = Split("GraveyardKeeperCoop.Multiplayer.RefugeeCampSnapshot+InfoEntry[]",
                    "this.queued = queued;", "int toSpawnCount = BoundedCount(data.refugee_to_spawn_ordered_list, MaxRefugeeEntries, \"queued refugees\");",
                    StateFieldManifest.RefugeeCampRecordPayloadId, "refugee_to_spawn_ordered_list"),
                ["music"] = Campaign("DLCRefugees.RefugeeCampMusic", "this.music = (RefugeeCampMusic)music;",
                    "bw.Write((byte)data.camp_music);", "data.camp_music = prepared.Data.camp_music;",
                    StateFieldManifest.RefugeeCampRecordPayloadId, "camp_music"),
                ["alarich"] = Campaign("DLCRefugees.RefugeeCampMusicAlarich", "this.alarich = (RefugeeCampMusicAlarich)alarich;",
                    "bw.Write((byte)data.camp_music_alarich);", "data.camp_music_alarich = prepared.Data.camp_music_alarich;",
                    StateFieldManifest.RefugeeCampRecordPayloadId, "camp_music_alarich")
            };
        }

        private static Dictionary<string, FieldSpec> BuildActiveFields() => new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
        {
            ["Id"] = Campaign("System.Int64", "new ActiveEntry { Id = reader.ReadInt64(), Home = ReadString(reader) }",
                "bw.Write(refugee.unique_id);", "idField.SetValue(row, entry.Id);",
                StateFieldManifest.RefugeeRecordPayloadId, "_unique_id"),
            ["Home"] = Campaign("System.String", "new ActiveEntry { Id = reader.ReadInt64(), Home = ReadString(reader) }",
                "WriteRefugeeString(bw, refugee.home_gd_point_tag);", "homeField.SetValue(row, entry.Home);",
                StateFieldManifest.RefugeeRecordPayloadId, "_home_gd_point_tag")
        };

        private static Dictionary<string, FieldSpec> BuildInfoFields() => new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
        {
            ["Id"] = Campaign("System.String", "new InfoEntry { Id = ReadString(reader), Tag = ReadString(reader) }",
                "WriteRefugeeString(bw, info.obj_id);", "new RefugeeInfo(entry.Id, entry.Tag)",
                StateFieldManifest.RefugeeInfoRecordPayloadId, "obj_id"),
            ["Tag"] = Campaign("System.String", "new InfoEntry { Id = ReadString(reader), Tag = ReadString(reader) }",
                "WriteRefugeeString(bw, info.custom_tag);", "new RefugeeInfo(entry.Id, entry.Tag)",
                StateFieldManifest.RefugeeInfoRecordPayloadId, "custom_tag")
        };

        private static FieldSpec Framing(string type, string capture, string codec) => new FieldSpec(type,
            StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming,
            capture, codec, string.Empty);

        private static FieldSpec Derived(string type, string capture, string codec) => new FieldSpec(type,
            StateOwnershipKind.Derived, StateFieldLane.LocalDerived, StateFieldDisposition.RecomputeLocally,
            capture, codec, string.Empty);

        private static FieldSpec Campaign(string type, string capture, string codec, string install,
            string nativePayload = null, string nativeField = null) => new FieldSpec(type,
            StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
            capture, codec, install, nativePayload, nativeField);

        private static FieldSpec Split(string type, string capture, string codec,
            string nativePayload, string nativeField) => new FieldSpec(type,
            StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign, StateFieldDisposition.RecurseIntoChildren,
            capture, codec, string.Empty, nativePayload, nativeField);

        private static Dictionary<string, FieldSpec> FieldsFor(string payloadId) => IsSnapshotPayload(payloadId)
            ? SnapshotFields : IsActivePayload(payloadId) ? ActiveFields : IsInfoPayload(payloadId) ? InfoFields : null;

        private static Dictionary<string, string> PhysicalFieldsFor(string payloadId) => IsSnapshotPayload(payloadId)
            ? SnapshotPhysical : IsActivePayload(payloadId) ? ActivePhysical : IsInfoPayload(payloadId) ? InfoPhysical : null;

        private static bool IsSnapshotPayload(string payloadId) => string.Equals(payloadId?.Trim(),
            StateFieldManifest.RefugeeCampSnapshotPayloadId, StringComparison.OrdinalIgnoreCase);

        private static bool IsActivePayload(string payloadId) => string.Equals(payloadId?.Trim(),
            StateFieldManifest.RefugeeActiveEntryPayloadId, StringComparison.OrdinalIgnoreCase);

        private static bool IsInfoPayload(string payloadId) => string.Equals(payloadId?.Trim(),
            StateFieldManifest.RefugeeInfoEntryPayloadId, StringComparison.OrdinalIgnoreCase);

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
