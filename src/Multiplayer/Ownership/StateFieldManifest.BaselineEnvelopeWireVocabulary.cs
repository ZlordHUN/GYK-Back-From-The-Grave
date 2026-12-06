using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Pins the actual session envelope records. Logical properties and their
    /// compiler backing fields are audited separately from the two private raw
    /// byte fields; computed status helpers have no invented backing fields.
    /// This is correlation/framing metadata only. It does not authenticate a
    /// peer or assign ownership to an opaque nested subsystem payload.
    /// </summary>
    internal static class BaselineEnvelopeWireProtocolVocabulary
    {
        private const BindingFlags InstanceFields = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags InstanceProperties = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static readonly Dictionary<string, BaselineEnvelopePayloadSpec> Payloads = BuildPayloads();

        internal static bool IsPayload(string payloadId) =>
            payloadId != null && Payloads.ContainsKey(payloadId.Trim().ToLowerInvariant());

        internal static bool EnsureAllCoverage()
        {
            foreach (var pair in Payloads)
                if (!StateFieldRecordGuard.EnsureCoverage(pair.Key, RuntimeType(pair.Value)))
                    return false;
            return true;
        }

        internal static string[] GetExpectedPhysicalFields(string payloadId)
        {
            if (payloadId == null || !Payloads.TryGetValue(payloadId.Trim().ToLowerInvariant(), out var spec))
                return new string[0];
            var fields = new List<string>();
            foreach (BaselineEnvelopeMemberSpec member in spec.Members)
                if (member.BackingFieldName != null) fields.Add(member.BackingFieldName);
            foreach (BaselineEnvelopeRawFieldSpec field in spec.RawFields) fields.Add(field.Name);
            fields.Sort(StringComparer.Ordinal);
            return fields.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateManifest(
            string payloadId, IList<StateFieldRule> rules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (payloadId == null || !Payloads.TryGetValue(payloadId.Trim().ToLowerInvariant(), out var spec))
                return diagnostics.ToArray();

            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            if (rules != null)
            {
                for (int i = 0; i < rules.Count; i++)
                {
                    StateFieldRule rule = rules[i];
                    if (rule == null || string.IsNullOrEmpty(rule.FieldName)) continue;
                    if (actual.ContainsKey(rule.FieldName))
                        diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.DuplicateField,
                            payloadId, rule.FieldName, "the baseline envelope member is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }
            }

            foreach (BaselineEnvelopeFieldSpec expected in spec.Rules)
            {
                if (!actual.TryGetValue(expected.Name, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, expected.Name, "the pinned session envelope requires this record member"));
                    continue;
                }
                bool ownerMismatch = expected.Derived
                    ? rule.Ownership != StateOwnershipKind.Derived ||
                      rule.Lane != StateFieldLane.LocalDerived ||
                      rule.Disposition != StateFieldDisposition.RecomputeLocally || rule.Serialized
                    : rule.Ownership != StateOwnershipKind.SessionRuntime ||
                      rule.Lane != StateFieldLane.Envelope ||
                      rule.Disposition != StateFieldDisposition.ConsumeAsFraming ||
                      rule.Serialized != expected.Serialized;
                if (ownerMismatch || rule.AnchorKind != StateFieldAnchor.BaselineEnvelopeWireField ||
                    !string.Equals(rule.AnchorName, expected.Name, StringComparison.Ordinal))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                        payloadId, expected.Name,
                        "owner, lane, disposition, serialized flag, or baseline envelope anchor differs from the pinned record"));
                }
                actual.Remove(expected.Name);
            }

            foreach (var unexpected in actual)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                    payloadId, unexpected.Key, "member is outside the pinned session envelope vocabulary"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (payloadId == null || !Payloads.TryGetValue(payloadId.Trim().ToLowerInvariant(), out var spec))
                return diagnostics.ToArray();
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, string.Empty, "the session envelope record type is unavailable"));
                return diagnostics.ToArray();
            }
            if (!string.Equals(recordType.Name, spec.TypeName, StringComparison.Ordinal) ||
                !string.Equals(recordType.Namespace, "GraveyardKeeperCoop.Multiplayer", StringComparison.Ordinal))
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, recordType.Name, "the runtime type is not the pinned session envelope record"));
            if (recordType.BaseType != typeof(object) || !recordType.IsSealed)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                    payloadId, recordType.Name, "session envelope records must be sealed and declare their complete shape directly"));

            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            PropertyInfo[] actualProperties = recordType.GetProperties(InstanceProperties);
            foreach (PropertyInfo property in actualProperties)
            {
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.DuplicateField,
                        payloadId, property.Name, "the session envelope declares a duplicate property"));
                else properties.Add(property.Name, property);
            }

            var fields = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type current = recordType; current != null && current != typeof(object); current = current.BaseType)
            {
                FieldInfo[] actualFields = current.GetFields(InstanceFields);
                foreach (FieldInfo field in actualFields)
                {
                    if (fields.ContainsKey(field.Name))
                        diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.DuplicateField,
                            payloadId, field.Name, "the session envelope shadows an inherited or declared backing field"));
                    else fields.Add(field.Name, field);
                }
            }

            var expectedBackingFields = new HashSet<string>(StringComparer.Ordinal);
            foreach (BaselineEnvelopeMemberSpec member in spec.Members)
                ValidateProperty(payloadId, member, properties, fields, expectedBackingFields, diagnostics);
            foreach (BaselineEnvelopeRawFieldSpec raw in spec.RawFields)
            {
                expectedBackingFields.Add(raw.Name);
                if (!fields.TryGetValue(raw.Name, out FieldInfo field))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, raw.Name, "the pinned private raw envelope field is missing"));
                    continue;
                }
                if (!field.IsPrivate || field.IsStatic || !field.IsInitOnly ||
                    !string.Equals(TypeSignature(field.FieldType), raw.TypeSignature, StringComparison.Ordinal))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, raw.Name, "the raw field visibility, immutability, or type changed"));
            }

            foreach (var actual in properties)
                if (!ContainsMember(spec.Members, actual.Key))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                        payloadId, actual.Key, "the session envelope has an unclassified logical property"));
            foreach (var actual in fields)
                if (!expectedBackingFields.Contains(actual.Key))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                        payloadId, actual.Key, "the session envelope has an unclassified physical field"));
            return diagnostics.ToArray();
        }

        private static void ValidateProperty(string payloadId, BaselineEnvelopeMemberSpec member,
            Dictionary<string, PropertyInfo> properties, Dictionary<string, FieldInfo> fields,
            HashSet<string> expectedBackingFields, List<StateFieldDiagnostic> diagnostics)
        {
            if (!properties.TryGetValue(member.Name, out PropertyInfo property))
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                    payloadId, member.Name, "the session envelope no longer declares this property"));
                return;
            }
            if (!string.Equals(TypeSignature(property.PropertyType), member.TypeSignature, StringComparison.Ordinal) ||
                property.GetIndexParameters().Length != 0 ||
                property.GetMethod == null || !property.GetMethod.IsPublic || property.SetMethod != null)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                    payloadId, member.Name, "the session envelope property type or immutable non-indexed getter shape changed"));

            if (member.BackingFieldName == null) return;
            expectedBackingFields.Add(member.BackingFieldName);
            if (!fields.TryGetValue(member.BackingFieldName, out FieldInfo backingField))
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                    payloadId, member.Name, "the pinned compiler backing field is missing"));
                return;
            }
            if (!backingField.IsPrivate || backingField.IsStatic || !backingField.IsInitOnly ||
                !string.Equals(TypeSignature(backingField.FieldType), member.TypeSignature, StringComparison.Ordinal))
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                    payloadId, member.Name, "the backing field name, visibility, immutability, or type changed"));
        }

        private static bool ContainsMember(BaselineEnvelopeMemberSpec[] members, string name)
        {
            foreach (BaselineEnvelopeMemberSpec member in members)
                if (string.Equals(member.Name, name, StringComparison.Ordinal)) return true;
            return false;
        }

        private static Type RuntimeType(BaselineEnvelopePayloadSpec spec) =>
            typeof(BaselineEnvelopeWireProtocolVocabulary).Assembly.GetType(
                "GraveyardKeeperCoop.Multiplayer." + spec.TypeName, false);

        internal static string TypeSignature(Type type)
        {
            if (type.IsArray)
                return TypeSignature(type.GetElementType()) + "[" +
                    new string(',', type.GetArrayRank() - 1) + "]";
            if (!type.IsGenericType) return type.FullName ?? type.Name;
            Type definition = type.GetGenericTypeDefinition();
            Type[] arguments = type.GetGenericArguments();
            var signature = new System.Text.StringBuilder(definition.FullName);
            signature.Append('<');
            for (int i = 0; i < arguments.Length; i++)
            {
                if (i > 0) signature.Append(',');
                signature.Append(TypeSignature(arguments[i]));
            }
            return signature.Append('>').ToString();
        }

        private static Dictionary<string, BaselineEnvelopePayloadSpec> BuildPayloads() =>
            new Dictionary<string, BaselineEnvelopePayloadSpec>(StringComparer.Ordinal)
            {
                [StateFieldManifest.StateBaselineEnvelopePayloadId] = new BaselineEnvelopePayloadSpec(
                    "StateBaselineMessage",
                    new[]
                    {
                        Auto("Request", "GraveyardKeeperCoop.Multiplayer.StateReceiverReady"),
                        Auto("Kind", "GraveyardKeeperCoop.Multiplayer.StateBaselineKind"),
                        Auto("Sequence", "System.UInt64"),
                        Computed("IsSnapshot", "System.Boolean"),
                        Computed("IsApplied", "System.Boolean"),
                        Computed("IsStale", "System.Boolean"),
                        Computed("SnapshotKind", "GraveyardKeeperCoop.Multiplayer.StateBaselineKind")
                    },
                    new[] { Raw("payload", "System.Byte[]"), Raw("digest", "System.Byte[]") },
                    new[]
                    {
                        Field("Request", true), Field("Kind", true), Field("Sequence", true),
                        Field("payload", true), Field("digest", true),
                        Field("IsSnapshot", false, derived: true), Field("IsApplied", false, derived: true),
                        Field("IsStale", false, derived: true), Field("SnapshotKind", false, derived: true)
                    }),
                [StateFieldManifest.StateReceiverReadyPayloadId] = new BaselineEnvelopePayloadSpec(
                    "StateReceiverReady",
                    new[]
                    {
                        Auto("LobbyId", "System.UInt64"), Auto("HostSteamId", "System.UInt64"),
                        Auto("SessionEpoch", "System.UInt64"), Auto("ActorSteamId", "System.UInt64"),
                        Auto("RequestId", "System.UInt64")
                    }, new BaselineEnvelopeRawFieldSpec[0],
                    new[]
                    {
                        Field("LobbyId", true), Field("HostSteamId", true), Field("SessionEpoch", true),
                        Field("ActorSteamId", true), Field("RequestId", true)
                    })
            };

        private static BaselineEnvelopeMemberSpec Auto(string name, string type) =>
            new BaselineEnvelopeMemberSpec(name, type, "<" + name + ">k__BackingField");
        private static BaselineEnvelopeMemberSpec Computed(string name, string type) =>
            new BaselineEnvelopeMemberSpec(name, type, null);
        private static BaselineEnvelopeRawFieldSpec Raw(string name, string type) =>
            new BaselineEnvelopeRawFieldSpec(name, type);
        private static BaselineEnvelopeFieldSpec Field(string name, bool serialized, bool derived = false) =>
            new BaselineEnvelopeFieldSpec(name, serialized, derived);
    }

    internal sealed class BaselineEnvelopePayloadSpec
    {
        internal BaselineEnvelopePayloadSpec(string typeName, BaselineEnvelopeMemberSpec[] members,
            BaselineEnvelopeRawFieldSpec[] rawFields, BaselineEnvelopeFieldSpec[] rules)
        { TypeName = typeName; Members = members; RawFields = rawFields; Rules = rules; }
        internal string TypeName { get; }
        internal BaselineEnvelopeMemberSpec[] Members { get; }
        internal BaselineEnvelopeRawFieldSpec[] RawFields { get; }
        internal BaselineEnvelopeFieldSpec[] Rules { get; }
    }

    internal sealed class BaselineEnvelopeMemberSpec
    {
        internal BaselineEnvelopeMemberSpec(string name, string typeSignature, string backingFieldName)
        { Name = name; TypeSignature = typeSignature; BackingFieldName = backingFieldName; }
        internal string Name { get; }
        internal string TypeSignature { get; }
        internal string BackingFieldName { get; }
    }

    internal sealed class BaselineEnvelopeRawFieldSpec
    {
        internal BaselineEnvelopeRawFieldSpec(string name, string typeSignature)
        { Name = name; TypeSignature = typeSignature; }
        internal string Name { get; }
        internal string TypeSignature { get; }
    }

    internal sealed class BaselineEnvelopeFieldSpec
    {
        internal BaselineEnvelopeFieldSpec(string name, bool serialized, bool derived)
        { Name = name; Serialized = serialized; Derived = derived; }
        internal string Name { get; }
        internal bool Serialized { get; }
        internal bool Derived { get; }
    }
}
