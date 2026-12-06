using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent shape and serialization-annotation vocabulary for the six
    /// native record types used by weather sync. This says nothing about Unity
    /// or SmartSerializer behavior, and it is separate from GWTH3 field maps.
    /// </summary>
    internal static class WeatherNativeRecordVocabulary
    {
        private const BindingFlags DeclaredInstanceFields = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static readonly RecordSpec[] Records = BuildRecords();
        private static readonly Dictionary<string, RecordSpec> RecordsByName = IndexRecords();
        private static readonly Dictionary<string, string> PayloadTypes = BuildPayloadTypes();
        private static readonly string[] SerializationAttributes =
        {
            "UnityEngine.SerializeField",
            // Exact CLR FullName observed on the installed Assembly-CSharp field.
            "SmartDontSerialize",
            // Inspect, but never accept, the near-name suffix form as the marker.
            "SmartDontSerializeAttribute",
            "System.NonSerializedAttribute"
        };

        internal static string[] PayloadIds
        {
            get
            {
                var result = new string[PayloadTypes.Count];
                PayloadTypes.Keys.CopyTo(result, 0);
                Array.Sort(result, StringComparer.Ordinal);
                return result;
            }
        }

        internal static bool IsPayload(string payloadId) =>
            payloadId != null && PayloadTypes.ContainsKey(payloadId.Trim().ToLowerInvariant());

        internal static bool EnsureCoverage(params Type[] actualTypes)
        {
            if (actualTypes == null || actualTypes.Length != Records.Length) return false;
            var byName = new Dictionary<string, Type>(StringComparer.Ordinal);
            for (int i = 0; i < actualTypes.Length; i++)
            {
                Type type = actualTypes[i];
                if (type == null || string.IsNullOrEmpty(type.FullName) || byName.ContainsKey(type.FullName)) return false;
                byName.Add(type.FullName, type);
            }
            foreach (RecordSpec record in Records)
                if (!byName.ContainsKey(record.TypeName)) return false;
            foreach (string payload in PayloadIds)
                if (!StateFieldRecordGuard.EnsureCoverage(payload, byName[PayloadTypes[payload]])) return false;
            return true;
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            string payload = payloadId == null ? string.Empty : payloadId.Trim().ToLowerInvariant();
            if (recordType == null || !PayloadTypes.TryGetValue(payload, out string typeName) ||
                !RecordsByName.TryGetValue(typeName, out RecordSpec spec))
                return new[] { Diagnostic(payload, string.Empty, "the native weather record type is not in the pinned vocabulary") };

            var diagnostics = new List<StateFieldDiagnostic>();
            AuditRecord(recordType, spec, payload, diagnostics);
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateManifest(string payloadId, IList<StateFieldRule> rules)
        {
            string payload = payloadId == null ? string.Empty : payloadId.Trim().ToLowerInvariant();
            if (!PayloadTypes.TryGetValue(payload, out string typeName) || !RecordsByName.TryGetValue(typeName, out RecordSpec spec))
                return new StateFieldDiagnostic[0];

            var expected = new Dictionary<string, FieldSpec>(StringComparer.Ordinal);
            AddFields(spec, expected);
            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            var diagnostics = new List<StateFieldDiagnostic>();
            if (rules != null)
            {
                for (int i = 0; i < rules.Count; i++)
                {
                    StateFieldRule rule = rules[i];
                    if (rule == null || string.IsNullOrEmpty(rule.FieldName)) continue;
                    if (actual.ContainsKey(rule.FieldName))
                        diagnostics.Add(Diagnostic(payload, rule.FieldName, "the native member is classified more than once"));
                    else
                        actual.Add(rule.FieldName, rule);
                }
            }
            foreach (KeyValuePair<string, FieldSpec> member in expected)
            {
                if (!actual.TryGetValue(member.Key, out StateFieldRule rule))
                {
                    diagnostics.Add(Diagnostic(payload, member.Key, "the native context requires a rule for this exact field"));
                    continue;
                }
                if (rule.AnchorKind != StateFieldAnchor.RecordMember ||
                    !string.Equals(rule.AnchorName, member.Key, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payload, member.Key, "the rule does not anchor this exact native record member"));
                if (rule.Serialized != member.Value.ReplicatedByGwth3)
                    diagnostics.Add(Diagnostic(payload, member.Key, "GWTH3 participation differs from the pinned native-to-wire map"));
                RuleExpectation expectedRule = ExpectedRule(payload, member.Key);
                if (rule.Ownership != expectedRule.Ownership || rule.Lane != expectedRule.Lane ||
                    rule.Disposition != expectedRule.Disposition)
                    diagnostics.Add(Diagnostic(payload, member.Key,
                        "the ownership context differs from the pinned shared/presentation split"));
            }
            foreach (KeyValuePair<string, StateFieldRule> member in actual)
                if (!expected.ContainsKey(member.Key))
                    diagnostics.Add(Diagnostic(payload, member.Key, "the context classifies a field outside the pinned native record"));
            return diagnostics.ToArray();
        }

        private static RuleExpectation ExpectedRule(string payload, string field)
        {
            if (payload == StateFieldManifest.WeatherNativeEngineDataPayloadId)
            {
                if (field == "state") return MatchLocal();
                if (field == "prev_state" || field == "stored_state") return Envelope();
                if (field == "nature_weather_line" || field == "forced_weather_line") return Split(StateFieldLane.SharedCampaign);
                if (field == "lut_controller") return Derived();
                if (field == "local_weather_line" || field == "lut_line" || field == "serialized_states")
                    return Split(StateFieldLane.MatchingEnvironmentPresentation);
            }
            if (payload == StateFieldManifest.WeatherNativeBaseSharedPayloadId ||
                payload == StateFieldManifest.WeatherNativeSwitchableSharedPayloadId ||
                payload == StateFieldManifest.WeatherNativeForcedPayloadId)
                return IsDerivedWeatherMember(field) ? Derived() : CampaignInstall();
            if (payload == StateFieldManifest.WeatherNativeBasePresentationPayloadId ||
                payload == StateFieldManifest.WeatherNativeSwitchablePresentationPayloadId)
                return IsDerivedWeatherMember(field) ? Derived() : PresentationInstall();
            if (payload == StateFieldManifest.WeatherNativeLutAtomPayloadId)
                return field == "lut_texture" ? Derived() : PresentationInstall();
            if (payload == StateFieldManifest.WeatherNativeSerializedStatePayloadId)
                return field == "name" || field == "type" ? Envelope() : PresentationInstall();
            return new RuleExpectation(StateOwnershipKind.Unclassified, StateFieldLane.LocalDerived,
                StateFieldDisposition.RecomputeLocally);
        }

        private static bool IsDerivedWeatherMember(string field) =>
            field == "_lut_texture" || field == "_cached_lut_texture_name";

        private static RuleExpectation Envelope() => new RuleExpectation(StateOwnershipKind.SessionRuntime,
            StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming);
        private static RuleExpectation MatchLocal() => new RuleExpectation(StateOwnershipKind.SessionRuntime,
            StateFieldLane.MatchingEnvironmentPresentation, StateFieldDisposition.MatchLocalWeatherContext);
        private static RuleExpectation Split(StateFieldLane lane) => new RuleExpectation(StateOwnershipKind.ContextualSplit,
            lane, StateFieldDisposition.RecurseIntoChildren);
        private static RuleExpectation CampaignInstall() => new RuleExpectation(StateOwnershipKind.Campaign,
            StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative);
        private static RuleExpectation PresentationInstall() => new RuleExpectation(StateOwnershipKind.SessionRuntime,
            StateFieldLane.MatchingEnvironmentPresentation, StateFieldDisposition.InstallMatchingEnvironmentPresentation);
        private static RuleExpectation Derived() => new RuleExpectation(StateOwnershipKind.Derived,
            StateFieldLane.LocalDerived, StateFieldDisposition.RecomputeLocally);

        private static void AddFields(RecordSpec spec, Dictionary<string, FieldSpec> fields)
        {
            if (RecordsByName.TryGetValue(spec.BaseTypeName, out RecordSpec parent)) AddFields(parent, fields);
            for (int i = 0; i < spec.Fields.Length; i++) fields.Add(spec.Fields[i].Name, spec.Fields[i]);
        }

        private static void AuditRecord(Type type, RecordSpec spec, string payload,
            List<StateFieldDiagnostic> diagnostics)
        {
            if (!string.Equals(type.FullName, spec.TypeName, StringComparison.Ordinal))
                diagnostics.Add(Diagnostic(payload, string.Empty, "the native type identity differs from the pinned record"));
            string baseName = type.BaseType == null ? string.Empty : type.BaseType.FullName;
            if (!string.Equals(baseName, spec.BaseTypeName, StringComparison.Ordinal))
                diagnostics.Add(Diagnostic(payload, string.Empty, "the native base type or inheritance owner differs"));
            int nestedAt = spec.TypeName.IndexOf('+');
            string expectedDeclaringType = nestedAt < 0 ? string.Empty : spec.TypeName.Substring(0, nestedAt);
            string actualDeclaringType = type.DeclaringType == null ? string.Empty : type.DeclaringType.FullName;
            if (!string.Equals(actualDeclaringType, expectedDeclaringType, StringComparison.Ordinal))
                diagnostics.Add(Diagnostic(payload, string.Empty, "the native type nesting owner differs"));
            if (type.IsValueType != spec.ValueType)
                diagnostics.Add(Diagnostic(payload, string.Empty, "the native class/struct kind differs"));
            // Serializable is a CLR metadata flag. Unity's Mono omits this
            // pseudo-attribute from CustomAttributeData while CoreCLR includes
            // it; checking that enumeration rejects every valid live record.
#pragma warning disable SYSLIB0050 // Inspect the installed game's metadata, not formatter serialization.
            if (((type.Attributes & TypeAttributes.Serializable) != 0) != spec.Serializable)
#pragma warning restore SYSLIB0050
                diagnostics.Add(Diagnostic(payload, string.Empty, "the native Serializable annotation differs"));

            FieldInfo[] fields = type.GetFields(DeclaredInstanceFields);
            var expected = new Dictionary<string, FieldSpec>(StringComparer.Ordinal);
            for (int i = 0; i < spec.Fields.Length; i++) expected.Add(spec.Fields[i].Name, spec.Fields[i]);
            for (int i = 0; i < fields.Length; i++)
            {
                FieldInfo field = fields[i];
                if (!expected.TryGetValue(field.Name, out FieldSpec member))
                {
                    diagnostics.Add(Diagnostic(payload, field.Name, "the native record has an unclassified instance field"));
                    continue;
                }
                expected.Remove(field.Name);
                if (!string.Equals(field.DeclaringType.FullName, spec.TypeName, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payload, field.Name, "the field moved to a different declaring type"));
                if (!string.Equals(TypeSignature(field.FieldType), member.TypeName, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payload, field.Name, "the field CLR type or array rank differs"));
                bool isPublic = (field.Attributes & FieldAttributes.FieldAccessMask) == FieldAttributes.Public;
                if (isPublic != member.IsPublic)
                    diagnostics.Add(Diagnostic(payload, field.Name, "the field visibility differs"));
                if (!SameSerializationAttributes(field.GetCustomAttributesData(), member.SerializationAttributes))
                    diagnostics.Add(Diagnostic(payload, field.Name, "the field serialization annotations differ"));
            }
            foreach (FieldSpec missing in expected.Values)
                diagnostics.Add(Diagnostic(payload, missing.Name, "the pinned native field is missing"));

            if (spec.BaseTypeName != "System.Object" && spec.BaseTypeName != "System.ValueType" &&
                RecordsByName.TryGetValue(spec.BaseTypeName, out RecordSpec parent))
                AuditRecord(type.BaseType, parent, payload, diagnostics);
        }

        private static bool SameSerializationAttributes(IList<CustomAttributeData> actual, string[] expected)
        {
            var names = new List<string>();
            for (int i = 0; i < actual.Count; i++)
            {
                string name = actual[i].AttributeType.FullName;
                if (Array.IndexOf(SerializationAttributes, name) >= 0) names.Add(name);
            }
            names.Sort(StringComparer.Ordinal);
            var wanted = (string[])expected.Clone();
            Array.Sort(wanted, StringComparer.Ordinal);
            if (names.Count != wanted.Length) return false;
            for (int i = 0; i < wanted.Length; i++)
                if (!string.Equals(names[i], wanted[i], StringComparison.Ordinal)) return false;
            return true;
        }

        private static string TypeSignature(Type type)
        {
            if (type.IsArray)
            {
                string rank = type.GetArrayRank() == 1 ? "[]" : "[" + new string(',', type.GetArrayRank() - 1) + "]";
                return TypeSignature(type.GetElementType()) + rank;
            }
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

        private static StateFieldDiagnostic Diagnostic(string payload, string field, string reason) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                payload, field, reason);

        private static Dictionary<string, string> BuildPayloadTypes() => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [StateFieldManifest.WeatherNativeEngineDataPayloadId] = "EnvironmentEngine+EnvironmentEngineData",
            [StateFieldManifest.WeatherNativeBaseSharedPayloadId] = "WeatherStateBase",
            [StateFieldManifest.WeatherNativeBasePresentationPayloadId] = "WeatherStateBase",
            [StateFieldManifest.WeatherNativeSwitchableSharedPayloadId] = "SwitchableWeatherState",
            [StateFieldManifest.WeatherNativeSwitchablePresentationPayloadId] = "SwitchableWeatherState",
            [StateFieldManifest.WeatherNativeForcedPayloadId] = "ForcedWeatherState",
            [StateFieldManifest.WeatherNativeLutAtomPayloadId] = "LUTAtom",
            [StateFieldManifest.WeatherNativeSerializedStatePayloadId] = "SmartWeatherState+SerializedWeatherState"
        };

        private static RecordSpec[] BuildRecords() => new[]
        {
            Record("EnvironmentEngine+EnvironmentEngineData", "System.Object", false, true,
                Field("state", "EnvironmentEngine+State"), Field("prev_state", "EnvironmentEngine+State"),
                Field("nature_weather_line", "System.Collections.Generic.List`1<SwitchableWeatherState>"),
                Field("local_weather_line", "System.Collections.Generic.List`1<SwitchableWeatherState>"),
                Field("forced_weather_line", "System.Collections.Generic.List`1<ForcedWeatherState>"),
                Field("lut_line", "System.Collections.Generic.List`1<LUTAtom>"),
                Field("lut_controller", "LUTController", true, false, "SmartDontSerialize"),
                Field("serialized_states", "System.Collections.Generic.List`1<SmartWeatherState+SerializedWeatherState>"),
                Field("stored_state", "System.Nullable`1<EnvironmentEngine+State>")),
            Record("WeatherStateBase", "System.Object", false, true,
                Field("t_start", "System.Single"), Field("t_atk", "System.Single"),
                Field("type", "SmartWeatherState+WeatherType"), Field("value", "System.Single"),
                Field("_lut_texture", "UnityEngine.Texture2D", false, false),
                Field("_lut_texture_name", "System.String", false, true, "UnityEngine.SerializeField"),
                Field("_cached_lut_texture_name", "System.String", false, false)),
            Record("SwitchableWeatherState", "WeatherStateBase", false, true,
                Field("preset_name", "System.String"), Field("do_dec_now", "System.Boolean"),
                Field("start_removing_time", "System.Single"), Field("t_dec", "System.Single")),
            Record("ForcedWeatherState", "WeatherStateBase", false, true,
                Field("t_flat", "System.Single"), Field("t_dec", "System.Single")),
            Record("LUTAtom", "System.Object", false, true,
                Field("lut_texture", "UnityEngine.Texture2D", true, false), Field("lut_name", "System.String"),
                Field("value", "System.Single")),
            Record("SmartWeatherState+SerializedWeatherState", "System.ValueType", true, true,
                Field("name", "System.String"), Field("controller_value", "System.Single"),
                Field("value", "System.Single"), Field("forced_value", "System.Single"),
                Field("nature_value", "System.Single"), Field("cur_amount", "System.Single"),
                Field("speed", "System.Single"), Field("max", "System.Single"),
                Field("type", "SmartWeatherState+WeatherType"), Field("enabled", "System.Boolean"),
                Field("previously_enabled", "System.Boolean"))
        };

        private static RecordSpec Record(string typeName, string baseTypeName, bool valueType,
            bool serializable, params FieldSpec[] fields) => new RecordSpec(typeName, baseTypeName, valueType, serializable, fields);

        private static FieldSpec Field(string name, string typeName, bool isPublic = true,
            bool replicatedByGwth3 = true, params string[] serializationAttributes) =>
            new FieldSpec(name, typeName, isPublic, replicatedByGwth3, serializationAttributes);

        private static Dictionary<string, RecordSpec> IndexRecords()
        {
            var result = new Dictionary<string, RecordSpec>(StringComparer.Ordinal);
            for (int i = 0; i < Records.Length; i++) result.Add(Records[i].TypeName, Records[i]);
            return result;
        }

        private sealed class RecordSpec
        {
            internal readonly string TypeName, BaseTypeName;
            internal readonly bool ValueType, Serializable;
            internal readonly FieldSpec[] Fields;
            internal RecordSpec(string typeName, string baseTypeName, bool valueType, bool serializable, FieldSpec[] fields)
            { TypeName = typeName; BaseTypeName = baseTypeName; ValueType = valueType; Serializable = serializable; Fields = fields; }
        }

        private sealed class FieldSpec
        {
            internal readonly string Name, TypeName;
            internal readonly bool IsPublic, ReplicatedByGwth3;
            internal readonly string[] SerializationAttributes;
            internal FieldSpec(string name, string typeName, bool isPublic, bool replicatedByGwth3, string[] serializationAttributes)
            { Name = name; TypeName = typeName; IsPublic = isPublic; ReplicatedByGwth3 = replicatedByGwth3; SerializationAttributes = serializationAttributes ?? new string[0]; }
        }

        private readonly struct RuleExpectation
        {
            internal readonly StateOwnershipKind Ownership;
            internal readonly StateFieldLane Lane;
            internal readonly StateFieldDisposition Disposition;
            internal RuleExpectation(StateOwnershipKind ownership, StateFieldLane lane,
                StateFieldDisposition disposition)
            { Ownership = ownership; Lane = lane; Disposition = disposition; }
        }
    }
}
