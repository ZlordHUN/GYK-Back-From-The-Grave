using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent vocabulary for the exact immutable fishing-recipe request
    /// record. Its four identity claims and two native selectors are framing
    /// only: neither fish nor craft IDs directly authorize a durable write.
    /// </summary>
    internal static class FishingRecipeUnlockWireProtocolVocabulary
    {
        private const BindingFlags InstanceMembers = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags StaticMembers = BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const string RecordFile = "Multiplayer/Gameplay/FishingRecipeUnlockMessage.cs";

        private sealed class FieldSpec
        {
            internal FieldSpec(string typeSignature, string capture, string codec)
            {
                TypeSignature = typeSignature;
                Capture = capture;
                Codec = codec;
            }

            internal string TypeSignature { get; }
            internal string Capture { get; }
            internal string Codec { get; }
        }

        private static readonly Dictionary<string, FieldSpec> Fields = new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
        {
            ["LobbyId"] = Wire("System.UInt64", "LobbyId = lobby;", "Number(lobby) + \"|\""),
            ["HostSteamId"] = Wire("System.UInt64", "HostSteamId = host;", "Number(host) + \"|\""),
            ["Epoch"] = Wire("System.UInt64", "Epoch = epoch;", "Number(epoch) + \"|\""),
            ["ActorSteamId"] = Wire("System.UInt64", "ActorSteamId = actor;", "Number(actor) + \"|\""),
            ["FishId"] = Wire("System.String", "FishId = fish;", "fishId + \"|\""),
            ["CraftId"] = Wire("System.String", "CraftId = craft;", "craftId + \"|\"")
        };

        internal static bool IsPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.FishingRecipeUnlockMessagePayloadId,
                StringComparison.OrdinalIgnoreCase);

        internal static bool IsExactLogicalField(string payloadId, string fieldName) =>
            IsPayload(payloadId) && fieldName != null && Fields.ContainsKey(fieldName);

        internal static bool EnsureAllCoverage() => StateFieldRecordGuard.EnsureCoverage(
            StateFieldManifest.FishingRecipeUnlockMessagePayloadId, RuntimeType());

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
                            payloadId, rule.FieldName, "fishing-recipe request member is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }
            }

            foreach (var expected in Fields)
            {
                if (!actual.TryGetValue(expected.Key, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, expected.Key, "the pinned six-field request record requires this exact logical member"));
                    continue;
                }
                FieldSpec spec = expected.Value;
                bool matches = rule.Ownership == StateOwnershipKind.SessionRuntime &&
                    rule.Lane == StateFieldLane.Envelope &&
                    rule.Disposition == StateFieldDisposition.ConsumeAsFraming && rule.Serialized &&
                    rule.AnchorKind == StateFieldAnchor.FishingRecipeUnlockWireField &&
                    string.Equals(rule.AnchorName, expected.Key, StringComparison.Ordinal) &&
                    string.Equals(rule.CaptureToken, spec.Capture, StringComparison.Ordinal) &&
                    string.Equals(rule.CodecToken, spec.Codec, StringComparison.Ordinal) &&
                    string.IsNullOrEmpty(rule.InstallToken) &&
                    string.Equals(rule.CaptureFile, RecordFile, StringComparison.Ordinal) &&
                    string.Equals(rule.CodecFile, RecordFile, StringComparison.Ordinal) &&
                    string.IsNullOrEmpty(rule.InstallFile) &&
                    string.IsNullOrEmpty(rule.SerializationCondition);
                if (!matches)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                        payloadId, expected.Key,
                        "owner, envelope lane, framing-only disposition, codec or exact fishing-recipe record anchor differs from the pinned vocabulary"));
                actual.Remove(expected.Key);
            }
            foreach (var unexpected in actual)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                    payloadId, unexpected.Key, "member is outside the pinned six-field fishing-recipe vocabulary"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (!IsPayload(payloadId)) return diagnostics.ToArray();
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, string.Empty, "the fishing-recipe request record type is unavailable"));
                return diagnostics.ToArray();
            }
            if (recordType.Name != "FishingRecipeUnlockMessage" ||
                recordType.Namespace != "GraveyardKeeperCoop.Multiplayer" || !recordType.IsNotPublic)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, recordType.Name, "runtime type is not the pinned internal FishingRecipeUnlockMessage record"));
            if (recordType.BaseType != typeof(object) || !recordType.IsSealed)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                    payloadId, recordType.Name, "the fishing-recipe request record must be sealed and declare its full shape directly"));

            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(InstanceMembers))
            {
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.DuplicateField,
                        payloadId, property.Name, "the fishing-recipe request declares a duplicate property"));
                else properties.Add(property.Name, property);
            }

            var fields = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type current = recordType; current != null && current != typeof(object); current = current.BaseType)
                foreach (FieldInfo field in current.GetFields(InstanceMembers))
                    if (fields.ContainsKey(field.Name))
                        diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.DuplicateField,
                            payloadId, field.Name, "the request record shadows an inherited or declared backing field"));
                    else fields.Add(field.Name, field);

            var expectedPhysical = new HashSet<string>(StringComparer.Ordinal);
            foreach (var expected in Fields)
            {
                string propertyName = expected.Key;
                string backingName = "<" + propertyName + ">k__BackingField";
                FieldSpec spec = expected.Value;
                expectedPhysical.Add(backingName);
                if (!properties.TryGetValue(propertyName, out PropertyInfo property))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, propertyName, "the pinned fishing-recipe logical property is missing"));
                else if (!string.Equals(property.PropertyType.FullName, spec.TypeSignature, StringComparison.Ordinal) ||
                    property.GetIndexParameters().Length != 0 || property.GetMethod == null ||
                    !property.GetMethod.IsPublic || property.SetMethod != null)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, propertyName, "the request property type or public getter-only shape changed"));

                if (!fields.TryGetValue(backingName, out FieldInfo backing))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, propertyName, "the exact private readonly request backing field is missing"));
                else if (!backing.IsPrivate || backing.IsStatic || !backing.IsInitOnly ||
                    !string.Equals(backing.FieldType.FullName, spec.TypeSignature, StringComparison.Ordinal))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, propertyName, "the request backing field name, visibility, readonly status or type changed"));
            }

            foreach (var actual in properties)
                if (!Fields.ContainsKey(actual.Key))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                        payloadId, actual.Key, "FishingRecipeUnlockMessage has an unclassified logical property"));
            foreach (var actual in fields)
                if (!expectedPhysical.Contains(actual.Key))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                        payloadId, actual.Key, "FishingRecipeUnlockMessage has an unclassified physical field"));
            var constants = new Dictionary<string, Tuple<Type, object>>(StringComparer.Ordinal)
            {
                ["Prefix"] = Tuple.Create(typeof(string), (object)"craft-fish-v1:"),
                ["MaxPayloadBytes"] = Tuple.Create(typeof(int), (object)1024),
                ["MaxIdentifierLength"] = Tuple.Create(typeof(int), (object)128)
            };
            foreach (FieldInfo field in recordType.GetFields(StaticMembers))
            {
                if (!constants.TryGetValue(field.Name, out Tuple<Type, object> expected) ||
                    !field.IsPublic || !field.IsStatic || !field.IsLiteral || field.IsInitOnly ||
                    field.FieldType != expected.Item1 || !Equals(field.GetRawConstantValue(), expected.Item2))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                        payloadId, field.Name, "only the three exact public protocol constants may be static"));
                else constants.Remove(field.Name);
            }
            foreach (string missing in constants.Keys)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                    payloadId, missing, "the exact protocol constant is missing"));

            ConstructorInfo[] constructors = recordType.GetConstructors(BindingFlags.Instance |
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            Type[] expectedArguments = { typeof(ulong), typeof(ulong), typeof(ulong), typeof(ulong), typeof(string), typeof(string) };
            bool constructorMatches = constructors.Length == 1 && constructors[0].IsPrivate;
            if (constructorMatches)
            {
                ParameterInfo[] parameters = constructors[0].GetParameters();
                constructorMatches = parameters.Length == expectedArguments.Length;
                for (int i = 0; constructorMatches && i < parameters.Length; i++)
                    constructorMatches = parameters[i].ParameterType == expectedArguments[i];
            }
            if (!constructorMatches)
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.CoverageMemberUndeclared,
                    payloadId, recordType.Name, "the complete request record must have one private (ulong x4, string x2) constructor"));
            return diagnostics.ToArray();
        }

        private static Type RuntimeType() => typeof(FishingRecipeUnlockWireProtocolVocabulary).Assembly.GetType(
            "GraveyardKeeperCoop.Multiplayer.FishingRecipeUnlockMessage", false);

        private static FieldSpec Wire(string type, string capture, string codec) => new FieldSpec(type, capture, codec);
    }
}
