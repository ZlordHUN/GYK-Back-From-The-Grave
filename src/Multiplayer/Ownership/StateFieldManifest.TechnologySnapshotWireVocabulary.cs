using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent exact vocabulary for TechSnapshot's four session fields,
    /// eleven named string slots, branch list, the native timer slot after the
    /// blacklist, and seven physical fields. This pins managed record shape and
    /// slot identities; it does not certify the legacy text event lane or the
    /// complete Steam transport queue.
    /// </summary>
    internal static class TechnologySnapshotWireVocabulary
    {
        private const BindingFlags DeclaredInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags AllInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic;
        private const int ExpectedStringListCount = 11;
        // Eleven string slots plus the timer slot that follows the blacklist.
        private const int ExpectedSlotCount = 12;

        private sealed class FieldSpec
        {
            internal FieldSpec(string typeName, StateOwnershipKind owner,
                StateFieldLane lane, StateFieldDisposition disposition,
                int slot, string captureToken, string captureFile,
                string codecToken, string codecFile, string installToken,
                string installFile)
            {
                TypeName = typeName;
                Owner = owner;
                Lane = lane;
                Disposition = disposition;
                Slot = slot;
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
            internal int Slot { get; }
            internal string CaptureToken { get; }
            internal string CaptureFile { get; }
            internal string CodecToken { get; }
            internal string CodecFile { get; }
            internal string InstallToken { get; }
            internal string InstallFile { get; }
        }

        private static readonly Dictionary<string, FieldSpec> Fields = BuildFields();

        internal static bool IsPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.TechnologySnapshotPayloadId,
                StringComparison.OrdinalIgnoreCase);

        internal static bool EnsureAllCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.TechnologySnapshotPayloadId,
                RuntimeType());

        internal static string[] GetExpectedPhysicalFields()
        {
            var result = new List<string>
            {
                "strings",
                "branches",
                "timers"
            };
            // Frame version 4 stores the global craft control flag in two plain
            // fields: a presence bit and the value. Versions 2 and 3 set the bit off.
            result.Add("globalCraftControl");
            result.Add("hasGlobalCraftControl");
            foreach (string name in new[] { "LobbyId", "HostSteamId", "Epoch", "Sequence" })
                result.Add("<" + name + ">k__BackingField");
            result.Sort(StringComparer.Ordinal);
            return result.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateManifest(
            string payloadId, IList<StateFieldRule> rules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (!IsPayload(payloadId)) return diagnostics.ToArray();
            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            if (rules != null)
            {
                for (int index = 0; index < rules.Count; index++)
                {
                    StateFieldRule rule = rules[index];
                    if (rule == null || string.IsNullOrEmpty(rule.FieldName)) continue;
                    if (actual.ContainsKey(rule.FieldName))
                        diagnostics.Add(Diagnostic(payloadId, rule.FieldName,
                            "technology snapshot field is classified more than once"));
                    else
                        actual.Add(rule.FieldName, rule);
                }
            }

            foreach (KeyValuePair<string, FieldSpec> expected in Fields)
            {
                if (!actual.TryGetValue(expected.Key, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, expected.Key, "the pinned technology snapshot requires this logical field"));
                    continue;
                }
                FieldSpec spec = expected.Value;
                if (rule.Ownership != spec.Owner || rule.Lane != spec.Lane ||
                    rule.Disposition != spec.Disposition || !rule.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.TechnologySnapshotWireField ||
                    !string.Equals(rule.AnchorName, expected.Key, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureToken, spec.CaptureToken, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureFile, spec.CaptureFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecToken, spec.CodecToken, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecFile, spec.CodecFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallToken, spec.InstallToken, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallFile, spec.InstallFile, StringComparison.Ordinal))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                        payloadId, expected.Key,
                        "owner, lane, disposition, serialization, role sites or named technology mapping differs from the pinned vocabulary"));
                }
                actual.Remove(expected.Key);
            }
            foreach (KeyValuePair<string, StateFieldRule> unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key,
                    "logical member is outside the pinned technology snapshot vocabulary"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (!IsPayload(payloadId)) return diagnostics.ToArray();
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, string.Empty, "the technology snapshot record type is unavailable"));
                return diagnostics.ToArray();
            }

            if (recordType.Name != "TechSnapshot" ||
                recordType.Namespace != "GraveyardKeeperCoop.Multiplayer" ||
                !recordType.IsNotPublic || !recordType.IsSealed || recordType.BaseType != typeof(object))
            {
                diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                    "runtime type is not the pinned internal sealed TechSnapshot record"));
            }

            var expectedProperties = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["LobbyId"] = "System.UInt64",
                ["HostSteamId"] = "System.UInt64",
                ["Epoch"] = "System.UInt64",
                ["Sequence"] = "System.UInt64"
            };
            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(AllInstance))
            {
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(Diagnostic(payloadId, property.Name,
                        "the technology snapshot declares a duplicate logical property"));
                else
                    properties.Add(property.Name, property);
            }
            foreach (KeyValuePair<string, string> expected in expectedProperties)
            {
                if (!properties.TryGetValue(expected.Key, out PropertyInfo property))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, expected.Key, "the pinned technology header property is missing"));
                    continue;
                }
                if (!string.Equals(TypeSignature(property.PropertyType), expected.Value, StringComparison.Ordinal) ||
                    property.GetIndexParameters().Length != 0 || property.GetMethod == null ||
                    !property.GetMethod.IsPublic || property.SetMethod != null)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, expected.Key, "the header property type or immutable getter-only shape changed"));
            }
            foreach (KeyValuePair<string, PropertyInfo> actual in properties)
                if (!expectedProperties.ContainsKey(actual.Key))
                    diagnostics.Add(Diagnostic(payloadId, actual.Key,
                        "TechSnapshot has an unclassified logical property"));

            var expectedPhysical = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["<LobbyId>k__BackingField"] = "System.UInt64",
                ["<HostSteamId>k__BackingField"] = "System.UInt64",
                ["<Epoch>k__BackingField"] = "System.UInt64",
                ["<Sequence>k__BackingField"] = "System.UInt64",
                ["strings"] = "System.String[][]",
                ["branches"] = "System.Int32[]",
                ["timers"] = "GraveyardKeeperCoop.Multiplayer.TechSnapshotTimer[]",
                ["globalCraftControl"] = "System.Boolean",
                ["hasGlobalCraftControl"] = "System.Boolean"
            };
            var physical = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type current = recordType; current != null && current != typeof(object); current = current.BaseType)
                foreach (FieldInfo field in current.GetFields(DeclaredInstance))
                    if (physical.ContainsKey(field.Name))
                        diagnostics.Add(Diagnostic(payloadId, field.Name,
                            "TechSnapshot shadows an inherited or declared field"));
                    else
                        physical.Add(field.Name, field);

            foreach (KeyValuePair<string, string> expected in expectedPhysical)
            {
                if (!physical.TryGetValue(expected.Key, out FieldInfo field))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, expected.Key, "the exact technology snapshot physical field is missing"));
                    continue;
                }
                if (!field.IsPrivate || field.IsStatic || !field.IsInitOnly ||
                    !string.Equals(TypeSignature(field.FieldType), expected.Value, StringComparison.Ordinal))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, expected.Key,
                        "physical field name, visibility, readonly status or CLR type changed"));
            }
            foreach (KeyValuePair<string, FieldInfo> actual in physical)
                if (!expectedPhysical.ContainsKey(actual.Key))
                    diagnostics.Add(Diagnostic(payloadId, actual.Key,
                        "TechSnapshot has an unclassified physical field"));

            // A tested record type may be a Reflection.Emit mutation fixture.
            // Resolve the production codec from this vocabulary's assembly so
            // unrelated manifest builds need no compile-time codec reference.
            Type codecType = typeof(TechnologySnapshotWireVocabulary).Assembly.GetType(
                "GraveyardKeeperCoop.Multiplayer.TechSnapshotCodec", false);
            diagnostics.AddRange(ValidateSlotConstants(codecType));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateSlotConstants(Type codecType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            const string payload = StateFieldManifest.TechnologySnapshotPayloadId;
            if (codecType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payload, "TechSnapshotCodec", "the technology codec type is unavailable"));
                return diagnostics.ToArray();
            }
            if (!HasConstant(codecType, "StringListCount", ExpectedStringListCount))
                diagnostics.Add(Diagnostic(payload, "StringListCount",
                    "the codec must declare exactly eleven string-list slots"));
            if (!HasConstant(codecType, "GameLogicBlacklist", 10))
                diagnostics.Add(Diagnostic(payload, "GameLogicBlacklist",
                    "the native GameLogics blacklist must remain slot ten"));
            var slots = new HashSet<int>();
            foreach (KeyValuePair<string, FieldSpec> field in Fields)
            {
                if (field.Value.Slot < 0) continue;
                if (!slots.Add(field.Value.Slot))
                    diagnostics.Add(Diagnostic(payload, field.Key, "two logical fields claim the same wire slot"));
                if (!HasConstant(codecType, field.Key, field.Value.Slot))
                    diagnostics.Add(Diagnostic(payload, field.Key,
                        "the codec constant no longer maps this named field to its pinned slot"));
            }
            if (slots.Count != ExpectedSlotCount)
                diagnostics.Add(Diagnostic(payload, "StringListCount",
                    "the pinned slot map is not the complete contiguous twelve-slot range"));
            for (int slot = 0; slot < ExpectedSlotCount; slot++)
                if (!slots.Contains(slot))
                    diagnostics.Add(Diagnostic(payload, "slot " + slot,
                        "the pinned slot map has a gap"));
            return diagnostics.ToArray();
        }

        internal static bool IsExactLogicalField(string fieldName) =>
            Fields.ContainsKey(fieldName ?? string.Empty);

        private static bool HasConstant(Type codecType, string name, int expected)
        {
            FieldInfo field = codecType.GetField(name, BindingFlags.Static |
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            return field != null && field.IsLiteral && field.FieldType == typeof(int) &&
                Convert.ToInt32(field.GetRawConstantValue()) == expected;
        }

        private static Type RuntimeType() => typeof(TechnologySnapshotWireVocabulary).Assembly.GetType(
            "GraveyardKeeperCoop.Multiplayer.TechSnapshot", false);

        private static StateFieldDiagnostic Diagnostic(string payload, string field, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                payload, field, message);

        private static string TypeSignature(Type type)
        {
            if (type.IsArray)
                return TypeSignature(type.GetElementType()) + "[" +
                    new string(',', type.GetArrayRank() - 1) + "]";
            return type.FullName ?? type.Name;
        }

        private static Dictionary<string, FieldSpec> BuildFields()
        {
            const string codec = "Multiplayer/Progression/TechSnapshotCodec.cs";
            const string state = "Multiplayer/Progression/TechSnapshotState.cs";
            var fields = new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["LobbyId"] = Framing("LobbyId = lobby;", "WriteUInt64(candidate, ref offset, lobby);", codec),
                ["HostSteamId"] = Framing("HostSteamId = host;", "WriteUInt64(candidate, ref offset, host);", codec),
                ["Epoch"] = Framing("Epoch = epoch;", "WriteUInt64(candidate, ref offset, epoch);", codec),
                ["Sequence"] = Framing("Sequence = sequence;", "WriteUInt64(candidate, ref offset, sequence);", codec),
                ["UnlockedTechs"] = Campaign("System.String[]", 0, "save.unlocked_techs,", "save.unlocked_techs = replacements[TechSnapshotCodec.UnlockedTechs];", state, codec),
                ["UnlockedCrafts"] = Campaign("System.String[]", 1, "save.unlocked_crafts,", "save.unlocked_crafts = replacements[TechSnapshotCodec.UnlockedCrafts];", state, codec),
                ["LockedCrafts"] = Campaign("System.String[]", 2, "save.locked_crafts,", "save.locked_crafts = replacements[TechSnapshotCodec.LockedCrafts];", state, codec),
                ["UnlockedWorks"] = Campaign("System.String[]", 3, "save.unlocked_works,", "save.unlocked_works = replacements[TechSnapshotCodec.UnlockedWorks];", state, codec),
                ["UnlockedPhrases"] = Campaign("System.String[]", 4, "save.unlocked_phrases,", "save.unlocked_phrases = replacements[TechSnapshotCodec.UnlockedPhrases];", state, codec),
                ["UnlockedPerks"] = Campaign("System.String[]", 5, "save.unlocked_perks,", "save.unlocked_perks = replacements[TechSnapshotCodec.UnlockedPerks];", state, codec),
                ["BlacklistedPhrases"] = Campaign("System.String[]", 6, "save.black_list_of_phrases,", "save.black_list_of_phrases = replacements[TechSnapshotCodec.BlacklistedPhrases];", state, codec),
                ["CompletedOneTimeCrafts"] = Campaign("System.String[]", 7, "save.completed_one_time_crafts,", "save.completed_one_time_crafts = replacements[TechSnapshotCodec.CompletedOneTimeCrafts];", state, codec),
                ["RevealedTechs"] = Campaign("System.String[]", 8, "save.revealed_techs,", "save.revealed_techs = replacements[TechSnapshotCodec.RevealedTechs];", state, codec),
                ["VisibleTechs"] = Campaign("System.String[]", 9, "save.visible_techs,", "save.visible_techs = replacements[TechSnapshotCodec.VisibleTechs];", state, codec),
                ["GameLogicBlacklist"] = Campaign("System.String[]", 10, "BlacklistField.GetValue(gameLogics) as List<string>", "blacklist = replacements[TechSnapshotCodec.GameLogicBlacklist];", state, codec),
                ["GameLogicTimers"] = new FieldSpec("GraveyardKeeperCoop.Multiplayer.TechSnapshotTimer[]", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative, 11,
                    "List<LogicData> logics = LogicsField.GetValue(gameLogics) as List<LogicData>;", state,
                    "WriteTimers(candidate, ref offset, frozenTimers);", codec,
                    "NextExecutionField.SetValue(write.Row, write.NextExecutionTime);", state),
                ["GlobalCraftControl"] = new FieldSpec("System.Boolean", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative, -1,
                    "save.has_global_craft_control", state,
                    "candidate[offset++] = globalCraftControl.Value", codec,
                    "save.has_global_craft_control = flag.Value;", state),
                ["UnlockedTechBranches"] = new FieldSpec("System.Int32[]", StateOwnershipKind.Campaign,
                    StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative, -1,
                    "List<int> sourceBranches = save.unlocked_tech_branches;", state,
                    "uint value = unchecked((uint)frozenBranches[index]);", codec,
                    "save.unlocked_tech_branches = replacementBranches;", state)
            };
            return fields;
        }

        private static FieldSpec Framing(string capture, string codecToken, string codecFile) =>
            new FieldSpec("System.UInt64", StateOwnershipKind.SessionRuntime,
                StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming, -1,
                capture, codecFile, codecToken, codecFile, string.Empty, string.Empty);

        private static FieldSpec Campaign(string typeName, int slot, string capture,
            string install, string stateFile, string codecFile) =>
            new FieldSpec(typeName, StateOwnershipKind.Campaign,
                StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative, slot,
                capture, stateFile, slot == 10
                    ? "WriteStrings(candidate, ref offset, frozenLists[GameLogicBlacklist]);"
                    : "WriteStrings(candidate, ref offset, frozenLists[listIndex]);",
                codecFile, install, stateFile);
    }
}
