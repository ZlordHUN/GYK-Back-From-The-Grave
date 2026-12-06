using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the exact six stored TimeSyncMessage fields.
    /// It pins each logical getter to its private readonly compiler backing
    /// field and CLR type; protocol version and outer framing are constants,
    /// not payload fields.
    /// </summary>
    internal static class TimeSyncWireProtocolVocabulary
    {
        private const BindingFlags InstanceMembers = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private sealed class FieldSpec
        {
            internal FieldSpec(string typeSignature, StateOwnershipKind owner, StateFieldLane lane,
                StateFieldDisposition disposition, StateFieldAnchor anchor, string anchorName)
            {
                TypeSignature = typeSignature;
                Owner = owner;
                Lane = lane;
                Disposition = disposition;
                Anchor = anchor;
                AnchorName = anchorName;
            }

            internal string TypeSignature { get; }
            internal StateOwnershipKind Owner { get; }
            internal StateFieldLane Lane { get; }
            internal StateFieldDisposition Disposition { get; }
            internal StateFieldAnchor Anchor { get; }
            internal string AnchorName { get; }
        }

        private static readonly Dictionary<string, FieldSpec> Fields = new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
        {
            ["LobbyId"] = Wire("System.UInt64", "LobbyId"),
            ["HostSteamId"] = Wire("System.UInt64", "HostSteamId"),
            ["SessionEpoch"] = Wire("System.UInt64", "SessionEpoch"),
            ["Sequence"] = Wire("System.UInt32", "Sequence"),
            ["Day"] = Clock("System.Int32", "save.day"),
            ["TimeK"] = Clock("System.Single", "clock.SetTimeK")
        };

        internal static bool IsPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.TimeSyncMessagePayloadId, StringComparison.OrdinalIgnoreCase);

        internal static bool IsClockSink(string payloadId, string fieldName, string sink) =>
            IsPayload(payloadId) && Fields.TryGetValue(fieldName ?? string.Empty, out FieldSpec spec) &&
            spec.Anchor == StateFieldAnchor.TimeSyncClockSink &&
            string.Equals(spec.AnchorName, sink, StringComparison.Ordinal);

        internal static bool EnsureAllCoverage()
        {
            Type recordType = RuntimeType();
            return StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.TimeSyncMessagePayloadId, recordType);
        }

        internal static string[] GetExpectedPhysicalFields()
        {
            var fields = new List<string>();
            foreach (string name in Fields.Keys) fields.Add("<" + name + ">k__BackingField");
            fields.Sort(StringComparer.Ordinal);
            return fields.ToArray();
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
                        diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.DuplicateField,
                            payloadId, rule.FieldName, "TimeSyncMessage member is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }
            }

            foreach (var expected in Fields)
            {
                if (!actual.TryGetValue(expected.Key, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, expected.Key, "the pinned TimeSync record requires this field"));
                    continue;
                }
                FieldSpec spec = expected.Value;
                if (rule.Ownership != spec.Owner || rule.Lane != spec.Lane ||
                    rule.Disposition != spec.Disposition || !rule.Serialized ||
                    rule.AnchorKind != spec.Anchor ||
                    !string.Equals(rule.AnchorName, spec.AnchorName, StringComparison.Ordinal))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                        payloadId, expected.Key,
                        "owner, lane, disposition, serialized flag or exact TimeSync anchor differs from the pinned vocabulary"));
                actual.Remove(expected.Key);
            }
            foreach (var unexpected in actual)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                    payloadId, unexpected.Key, "member is outside the pinned six-field TimeSync vocabulary"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (!IsPayload(payloadId)) return diagnostics.ToArray();
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, string.Empty, "the TimeSync record type is unavailable"));
                return diagnostics.ToArray();
            }
            if (recordType.Name != "TimeSyncMessage" || recordType.Namespace != "GraveyardKeeperCoop.Network" ||
                !recordType.IsNotPublic)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, recordType.Name, "runtime type is not the pinned internal TimeSyncMessage record"));
            if (recordType.BaseType != typeof(object) || !recordType.IsSealed)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                    payloadId, recordType.Name, "TimeSyncMessage must be sealed and declare its complete shape directly"));

            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(InstanceMembers))
            {
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.DuplicateField,
                        payloadId, property.Name, "the TimeSync record declares a duplicate property"));
                else properties.Add(property.Name, property);
            }
            var fields = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type current = recordType; current != null && current != typeof(object); current = current.BaseType)
                foreach (FieldInfo field in current.GetFields(InstanceMembers))
                    if (fields.ContainsKey(field.Name))
                        diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.DuplicateField,
                            payloadId, field.Name, "the TimeSync record shadows an inherited or declared backing field"));
                    else fields.Add(field.Name, field);

            var expectedPhysical = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in Fields)
            {
                string propertyName = pair.Key;
                string backingName = "<" + propertyName + ">k__BackingField";
                expectedPhysical.Add(backingName);
                if (!properties.TryGetValue(propertyName, out PropertyInfo property))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, propertyName, "the pinned TimeSync logical property is missing"));
                }
                else if (!string.Equals(BaselineEnvelopeWireProtocolVocabulary.TypeSignature(property.PropertyType),
                             pair.Value.TypeSignature, StringComparison.Ordinal) ||
                         property.GetIndexParameters().Length != 0 || property.GetMethod == null ||
                         !property.GetMethod.IsAssembly || property.SetMethod != null)
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, propertyName, "the TimeSync property type or internal getter-only shape changed"));
                }

                if (!fields.TryGetValue(backingName, out FieldInfo backing))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, propertyName, "the exact TimeSync auto-property backing field is missing"));
                }
                else if (!backing.IsPrivate || backing.IsStatic || !backing.IsInitOnly ||
                         !string.Equals(BaselineEnvelopeWireProtocolVocabulary.TypeSignature(backing.FieldType),
                             pair.Value.TypeSignature, StringComparison.Ordinal))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, propertyName, "the TimeSync backing field name, visibility, readonly status or type changed"));
                }
            }
            foreach (var actual in properties)
                if (!Fields.ContainsKey(actual.Key))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                        payloadId, actual.Key, "TimeSyncMessage has an unclassified logical property"));
            foreach (var actual in fields)
                if (!expectedPhysical.Contains(actual.Key))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                        payloadId, actual.Key, "TimeSyncMessage has an unclassified physical field"));
            return diagnostics.ToArray();
        }

        private static Type RuntimeType() => typeof(TimeSyncWireProtocolVocabulary).Assembly.GetType(
            "GraveyardKeeperCoop.Network.TimeSyncMessage", false);

        private static FieldSpec Wire(string type, string fieldName) => new FieldSpec(type, StateOwnershipKind.SessionRuntime,
            StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.TimeSyncWireField,
            fieldName);

        private static FieldSpec Clock(string type, string sink) => new FieldSpec(type, StateOwnershipKind.Campaign,
            StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
            StateFieldAnchor.TimeSyncClockSink, sink);
    }
}
