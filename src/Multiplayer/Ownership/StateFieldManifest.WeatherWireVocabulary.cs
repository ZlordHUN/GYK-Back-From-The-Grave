using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent weather DTO vocabulary. Logical auto-property names map to
    /// their exact compiler backing fields and CLR types. Context-specific
    /// manifests can classify reused DTOs differently without weakening this
    /// complete physical-shape audit.
    /// </summary>
    internal static class WeatherWireProtocolVocabulary
    {
        private const BindingFlags InstanceFields = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags InstanceProperties = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static readonly Dictionary<string, WeatherPayloadSpec> Payloads = BuildPayloads();

        internal static string[] PayloadIds
        {
            get
            {
                var result = new string[Payloads.Count];
                Payloads.Keys.CopyTo(result, 0);
                Array.Sort(result, StringComparer.Ordinal);
                return result;
            }
        }

        internal static bool IsPayload(string payloadId) =>
            payloadId != null && Payloads.ContainsKey(payloadId.Trim().ToLowerInvariant());

        internal static bool EnsureAllCoverage()
        {
            foreach (string payloadId in PayloadIds)
            {
                WeatherPayloadSpec spec = Payloads[payloadId];
                if (!StateFieldRecordGuard.EnsureCoverage(payloadId, RuntimeType(spec)))
                    return false;
            }
            return true;
        }

        internal static WeatherWireFieldSpec[] GetExpectedFields(string payloadId)
        {
            if (payloadId == null || !Payloads.TryGetValue(payloadId.Trim().ToLowerInvariant(), out var spec))
                return new WeatherWireFieldSpec[0];
            return (WeatherWireFieldSpec[])spec.Rules.Clone();
        }

        internal static WeatherWireMemberSpec[] GetExpectedMembers(string payloadId)
        {
            if (payloadId == null || !Payloads.TryGetValue(payloadId.Trim().ToLowerInvariant(), out var spec))
                return new WeatherWireMemberSpec[0];
            return (WeatherWireMemberSpec[])spec.Members.Clone();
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
                            payloadId, rule.FieldName, "the weather wire property is classified more than once"));
                    else
                        actual.Add(rule.FieldName, rule);
                }
            }

            for (int i = 0; i < spec.Rules.Length; i++)
            {
                WeatherWireFieldSpec expected = spec.Rules[i];
                if (!actual.TryGetValue(expected.Name, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, expected.Name, "the pinned weather context requires this property"));
                    continue;
                }
                if (rule.Ownership != expected.Ownership || rule.Lane != expected.Lane ||
                    rule.Disposition != expected.Disposition || rule.Serialized != expected.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.WeatherWireField ||
                    !string.Equals(rule.AnchorName, expected.Name, StringComparison.Ordinal))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                        payloadId, expected.Name,
                        "owner, lane, disposition, serialized flag, or weather property anchor differs from the pinned context"));
                }
                actual.Remove(expected.Name);
            }

            foreach (var unexpected in actual)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                    payloadId, unexpected.Key, "property is outside the pinned weather context"));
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
                    payloadId, string.Empty, "the weather DTO type is unavailable"));
                return diagnostics.ToArray();
            }

            if (!string.Equals(recordType.Name, spec.TypeName, StringComparison.Ordinal) ||
                !string.Equals(recordType.Namespace, "GraveyardKeeperCoop.Multiplayer", StringComparison.Ordinal))
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, recordType.Name, "the runtime type is not the pinned weather DTO"));
                return diagnostics.ToArray();
            }
            if (recordType.BaseType != typeof(object) || !recordType.IsSealed)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                    payloadId, recordType.Name, "weather DTOs must remain sealed and declare their full shape directly"));

            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            PropertyInfo[] actualProperties = recordType.GetProperties(InstanceProperties);
            for (int i = 0; i < actualProperties.Length; i++)
            {
                PropertyInfo property = actualProperties[i];
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.DuplicateField,
                        payloadId, property.Name, "the weather DTO declares a duplicate property"));
                else
                    properties.Add(property.Name, property);
            }

            var fields = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            FieldInfo[] actualFields = recordType.GetFields(InstanceFields);
            for (int i = 0; i < actualFields.Length; i++)
            {
                FieldInfo field = actualFields[i];
                if (fields.ContainsKey(field.Name))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.DuplicateField,
                        payloadId, field.Name, "the weather DTO declares a duplicate backing field"));
                else
                    fields.Add(field.Name, field);
            }

            var expectedBackingFields = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < spec.Members.Length; i++)
            {
                WeatherWireMemberSpec member = spec.Members[i];
                if (!properties.TryGetValue(member.Name, out PropertyInfo property))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, member.Name, "the weather DTO no longer declares this property"));
                    continue;
                }
                if (!string.Equals(TypeSignature(property.PropertyType), member.TypeSignature, StringComparison.Ordinal) ||
                    property.GetMethod == null || !property.GetMethod.IsPublic || property.SetMethod != null)
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, member.Name, "the weather property type or immutable getter shape changed"));
                }

                if (member.HasBackingField)
                {
                    expectedBackingFields.Add(member.BackingFieldName);
                    if (!fields.TryGetValue(member.BackingFieldName, out FieldInfo backingField))
                    {
                        diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                            payloadId, member.Name, "the pinned compiler backing field is missing"));
                        continue;
                    }
                    if (!backingField.IsPrivate || backingField.IsStatic || !backingField.IsInitOnly ||
                        !string.Equals(TypeSignature(backingField.FieldType), member.TypeSignature, StringComparison.Ordinal))
                    {
                        diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                            payloadId, member.Name, "the backing field name, visibility, immutability, or type changed"));
                    }
                }
            }

            foreach (var actual in properties)
                if (!ContainsMember(spec.Members, actual.Key))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                        payloadId, actual.Key, "the weather DTO has an unclassified logical property"));
            foreach (var actual in fields)
                if (!expectedBackingFields.Contains(actual.Key))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                        payloadId, actual.Key, "the weather DTO has an unclassified physical field"));
            return diagnostics.ToArray();
        }

        private static bool ContainsMember(WeatherWireMemberSpec[] members, string name)
        {
            for (int i = 0; i < members.Length; i++)
                if (string.Equals(members[i].Name, name, StringComparison.Ordinal)) return true;
            return false;
        }

        private static Type RuntimeType(WeatherPayloadSpec spec)
        {
            return typeof(WeatherWireProtocolVocabulary).Assembly.GetType(
                "GraveyardKeeperCoop.Multiplayer." + spec.TypeName, throwOnError: false);
        }

        private static string TypeSignature(Type type)
        {
            if (type.IsArray) return TypeSignature(type.GetElementType()) + "[]";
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
            signature.Append('>');
            return signature.ToString();
        }

        private static Dictionary<string, WeatherPayloadSpec> BuildPayloads()
        {
            var payloads = new Dictionary<string, WeatherPayloadSpec>(StringComparer.Ordinal)
            {
                [StateFieldManifest.WeatherSnapshotPayloadId] = Payload("WeatherSnapshot",
                    Members(
                        Auto("LobbyId", "System.UInt64"), Auto("HostSteamId", "System.UInt64"),
                        Auto("Epoch", "System.UInt64"), Auto("Sequence", "System.UInt64"),
                        Auto("Day", "System.Int32"), Auto("TimeK", "System.Single"),
                        Auto("WeatherIsForced", "System.Boolean"),
                        Auto("Scalars", "System.Collections.Generic.IList`1<GraveyardKeeperCoop.Multiplayer.WeatherScalar>"),
                        Auto("NatureWeatherLine", "System.Collections.Generic.IList`1<GraveyardKeeperCoop.Multiplayer.SwitchableWeatherWire>"),
                        Auto("ForcedWeatherLine", "System.Collections.Generic.IList`1<GraveyardKeeperCoop.Multiplayer.ForcedWeatherWire>"),
                        Auto("EngineState", "System.Int32"), Auto("PreviousState", "System.Int32"),
                        Auto("StoredState", "System.Nullable`1<System.Int32>"),
                        Computed("HasStoredState", "System.Boolean"), Auto("AutoAdjustTime", "System.Boolean"),
                        Auto("EnvironmentPresetName", "System.String"), Auto("StoredEnvironmentPresetName", "System.String"),
                        Auto("LocalWeatherLine", "System.Collections.Generic.IList`1<GraveyardKeeperCoop.Multiplayer.SwitchableWeatherWire>"),
                        Auto("LutLine", "System.Collections.Generic.IList`1<GraveyardKeeperCoop.Multiplayer.LutAtomWire>"),
                        Auto("SerializedStates", "System.Collections.Generic.IList`1<GraveyardKeeperCoop.Multiplayer.SerializedWeatherStateWire>")),
                    SnapshotRules()),
                [StateFieldManifest.WeatherScalarSharedPayloadId] = Payload("WeatherScalar",
                    Members(Auto("Type", "System.Int32"), Auto("Value", "System.Single"), Auto("ForcedValue", "System.Single"),
                        Auto("NatureValue", "System.Single"), Auto("ControllerValue", "System.Single"),
                        Auto("CurrentAmount", "System.Single"), Auto("Speed", "System.Single"), Auto("Max", "System.Single")),
                    Session("Type"), Shared("NatureValue")),
                [StateFieldManifest.WeatherScalarPresentationPayloadId] = Payload("WeatherScalar",
                    Members(Auto("Type", "System.Int32"), Auto("Value", "System.Single"), Auto("ForcedValue", "System.Single"),
                        Auto("NatureValue", "System.Single"), Auto("ControllerValue", "System.Single"),
                        Auto("CurrentAmount", "System.Single"), Auto("Speed", "System.Single"), Auto("Max", "System.Single")),
                    Session("Type"), PresentationSource("Value"), PresentationSource("ForcedValue"),
                    PresentationSource("NatureValue"), PresentationSource("ControllerValue"),
                    PresentationSource("CurrentAmount"), Presentation("Speed"), Presentation("Max")),
                [StateFieldManifest.WeatherBaseSharedPayloadId] = Payload("WeatherBaseWire",
                    Members(Auto("StartTime", "System.Single"), Auto("AttackTime", "System.Single"), Auto("Type", "System.Int32"),
                        Auto("Value", "System.Single"), Auto("LutTextureName", "System.String")),
                    CampaignInstall("StartTime"), CampaignInstall("AttackTime"), CampaignInstall("Type"),
                    CampaignInstall("Value"), CampaignInstall("LutTextureName")),
                [StateFieldManifest.WeatherBasePresentationPayloadId] = Payload("WeatherBaseWire",
                    Members(Auto("StartTime", "System.Single"), Auto("AttackTime", "System.Single"), Auto("Type", "System.Int32"),
                        Auto("Value", "System.Single"), Auto("LutTextureName", "System.String")),
                    Presentation("StartTime"), Presentation("AttackTime"), Presentation("Type"),
                    Presentation("Value"), Presentation("LutTextureName")),
                [StateFieldManifest.WeatherSwitchableSharedPayloadId] = Payload("SwitchableWeatherWire",
                    Members(Auto("PresetName", "System.String"),
                        Auto("BaseState", "GraveyardKeeperCoop.Multiplayer.WeatherBaseWire"),
                        Auto("DoDecNow", "System.Boolean"), Auto("StartRemovingTime", "System.Single"), Auto("DecTime", "System.Single")),
                    CampaignInstall("PresetName"), Split("BaseState", StateFieldLane.SharedCampaign),
                    CampaignInstall("DoDecNow"), CampaignInstall("StartRemovingTime"), CampaignInstall("DecTime")),
                [StateFieldManifest.WeatherSwitchablePresentationPayloadId] = Payload("SwitchableWeatherWire",
                    Members(Auto("PresetName", "System.String"),
                        Auto("BaseState", "GraveyardKeeperCoop.Multiplayer.WeatherBaseWire"),
                        Auto("DoDecNow", "System.Boolean"), Auto("StartRemovingTime", "System.Single"), Auto("DecTime", "System.Single")),
                    Presentation("PresetName"), Split("BaseState", StateFieldLane.MatchingEnvironmentPresentation),
                    Presentation("DoDecNow"), Presentation("StartRemovingTime"), Presentation("DecTime")),
                [StateFieldManifest.WeatherForcedPayloadId] = Payload("ForcedWeatherWire",
                    Members(Auto("BaseState", "GraveyardKeeperCoop.Multiplayer.WeatherBaseWire"),
                        Auto("FlatTime", "System.Single"), Auto("DecTime", "System.Single")),
                    Split("BaseState", StateFieldLane.SharedCampaign), CampaignInstall("FlatTime"), CampaignInstall("DecTime")),
                [StateFieldManifest.WeatherLutPayloadId] = Payload("LutAtomWire",
                    Members(Auto("LutName", "System.String"), Auto("Value", "System.Single")),
                    Presentation("LutName"), Presentation("Value")),
                [StateFieldManifest.WeatherSerializedStatePayloadId] = Payload("SerializedWeatherStateWire",
                    Members(Auto("Name", "System.String"), Auto("Type", "System.Int32"),
                        Auto("ControllerValue", "System.Single"), Auto("Value", "System.Single"),
                        Auto("ForcedValue", "System.Single"), Auto("NatureValue", "System.Single"),
                        Auto("CurrentAmount", "System.Single"), Auto("Speed", "System.Single"),
                        Auto("Max", "System.Single"), Auto("Enabled", "System.Boolean"), Auto("PreviouslyEnabled", "System.Boolean")),
                    Session("Name"), Session("Type"), Presentation("ControllerValue"), Presentation("Value"),
                    Presentation("ForcedValue"), Presentation("NatureValue"), Presentation("CurrentAmount"),
                    Presentation("Speed"), Presentation("Max"), Presentation("Enabled"), Presentation("PreviouslyEnabled"))
            };
            return payloads;
        }

        private static WeatherPayloadSpec Payload(string type, WeatherWireMemberSpec[] members,
            params WeatherWireFieldSpec[] rules) => new WeatherPayloadSpec(type, members, rules);
        private static WeatherWireMemberSpec[] Members(params WeatherWireMemberSpec[] members) => members;
        private static WeatherWireMemberSpec Auto(string name, string type) =>
            new WeatherWireMemberSpec(name, "<" + name + ">k__BackingField", type, true);
        private static WeatherWireMemberSpec Computed(string name, string type) =>
            new WeatherWireMemberSpec(name, string.Empty, type, false);
        private static WeatherWireFieldSpec Field(string name, StateOwnershipKind ownership,
            StateFieldLane lane, StateFieldDisposition disposition) =>
            new WeatherWireFieldSpec(name, ownership, lane, disposition, true);
        private static WeatherWireFieldSpec Session(string name) => Field(name,
            StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming);
        private static WeatherWireFieldSpec Shared(string name) => Field(name,
            StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative);
        private static WeatherWireFieldSpec CampaignInstall(string name) => Shared(name);
        private static WeatherWireFieldSpec Presentation(string name) => Field(name,
            StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation,
            StateFieldDisposition.InstallMatchingEnvironmentPresentation);
        private static WeatherWireFieldSpec PresentationSource(string name) => Field(name,
            StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation,
            StateFieldDisposition.ReadOnlySource);
        private static WeatherWireFieldSpec MatchContext(string name) => Field(name,
            StateOwnershipKind.SessionRuntime, StateFieldLane.MatchingEnvironmentPresentation,
            StateFieldDisposition.MatchLocalWeatherContext);
        private static WeatherWireFieldSpec Source(string name) => Field(name,
            StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, StateFieldDisposition.ReadOnlySource);
        private static WeatherWireFieldSpec Split(string name, StateFieldLane lane) => Field(name,
            StateOwnershipKind.ContextualSplit, lane, StateFieldDisposition.RecurseIntoChildren);

        private static WeatherWireFieldSpec[] SnapshotRules() => new[]
        {
            Session("LobbyId"), Session("HostSteamId"), Session("Epoch"), Session("Sequence"),
            Source("Day"), Source("TimeK"), Presentation("WeatherIsForced"),
            Split("Scalars", StateFieldLane.MatchingEnvironmentPresentation),
            Split("NatureWeatherLine", StateFieldLane.SharedCampaign), Split("ForcedWeatherLine", StateFieldLane.SharedCampaign),
            MatchContext("EngineState"), Session("PreviousState"), Session("StoredState"),
            Field("HasStoredState", StateOwnershipKind.Derived, StateFieldLane.LocalDerived, StateFieldDisposition.RecomputeLocally),
            PresentationSource("AutoAdjustTime"), MatchContext("EnvironmentPresetName"),
            PresentationSource("StoredEnvironmentPresetName"),
            Split("LocalWeatherLine", StateFieldLane.MatchingEnvironmentPresentation),
            Split("LutLine", StateFieldLane.MatchingEnvironmentPresentation),
            Split("SerializedStates", StateFieldLane.MatchingEnvironmentPresentation)
        };
    }

    internal sealed class WeatherPayloadSpec
    {
        internal WeatherPayloadSpec(string typeName, WeatherWireMemberSpec[] members, WeatherWireFieldSpec[] rules)
        { TypeName = typeName; Members = members; Rules = rules; }
        internal string TypeName { get; }
        internal WeatherWireMemberSpec[] Members { get; }
        internal WeatherWireFieldSpec[] Rules { get; }
    }

    internal sealed class WeatherWireMemberSpec
    {
        internal WeatherWireMemberSpec(string name, string backingFieldName, string typeSignature, bool hasBackingField)
        { Name = name; BackingFieldName = backingFieldName; TypeSignature = typeSignature; HasBackingField = hasBackingField; }
        internal string Name { get; }
        internal string BackingFieldName { get; }
        internal string TypeSignature { get; }
        internal bool HasBackingField { get; }
    }

    internal sealed class WeatherWireFieldSpec
    {
        internal WeatherWireFieldSpec(string name, StateOwnershipKind ownership, StateFieldLane lane,
            StateFieldDisposition disposition, bool serialized)
        { Name = name; Ownership = ownership; Lane = lane; Disposition = disposition; Serialized = serialized; }
        internal string Name { get; }
        internal StateOwnershipKind Ownership { get; }
        internal StateFieldLane Lane { get; }
        internal StateFieldDisposition Disposition { get; }
        internal bool Serialized { get; }
    }
}
