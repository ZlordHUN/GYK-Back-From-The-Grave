using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent logical, native-parent and CLR-shape vocabulary for the
    /// existing sparse v4 craft workstation projection. The station owner lease
    /// remains the authority to install this projection; this vocabulary does
    /// not certify delivery, callback atomicity or complete world state.
    /// </summary>
    internal static class CraftSnapshotWireProtocolVocabulary
    {
        private const BindingFlags DeclaredInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags AllMembers = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic;
        private const string Namespace = "GraveyardKeeperCoop.Multiplayer";
        private const string SnapshotFile = "Multiplayer/Gameplay/CraftSnapshotCodec.cs";
        private const string EntryFile = "Multiplayer/Gameplay/CraftSync.SnapshotRecords.cs";
        private const string CaptureFile = "Multiplayer/Gameplay/CraftNativeCapture.cs";
        private const string CodecFile = "Multiplayer/Gameplay/CraftSnapshotCodec.cs";
        private const string PreparationFile = "Multiplayer/Gameplay/CraftSync.Preparation.cs";
        private const string PublishCaptureFile = "Multiplayer/Gameplay/CraftSync.Capture.cs";
        private const string ApplyFile = "Multiplayer/Gameplay/CraftSync.cs";
        private const string EntryArrayType = "<craft-state-entry-vector>";
        private const string QueueListType = "<craft-queue-entry-list>";
        private const string StringListType = "<craft-string-list>";
        private const string SingleListType = "<craft-single-list>";

        private sealed class FieldSpec
        {
            internal FieldSpec(string typeName, StateOwnershipKind owner, StateFieldLane lane,
                StateFieldDisposition disposition, string capture, string codec, string install,
                string captureFile, string codecFile, string installFile, string condition = "",
                string nativeField = null)
            {
                TypeName = typeName;
                Owner = owner;
                Lane = lane;
                Disposition = disposition;
                Capture = capture;
                Codec = codec;
                Install = install;
                CaptureFile = captureFile;
                CodecFile = codecFile;
                InstallFile = installFile;
                Condition = condition;
                NativeField = nativeField;
            }

            internal string TypeName { get; }
            internal StateOwnershipKind Owner { get; }
            internal StateFieldLane Lane { get; }
            internal StateFieldDisposition Disposition { get; }
            internal string Capture { get; }
            internal string Codec { get; }
            internal string Install { get; }
            internal string CaptureFile { get; }
            internal string CodecFile { get; }
            internal string InstallFile { get; }
            internal string Condition { get; }
            internal string NativeField { get; }
        }

        private static readonly Dictionary<string, FieldSpec> SnapshotFields = BuildSnapshotFields();
        private static readonly Dictionary<string, FieldSpec> EntryFields = BuildEntryFields();
        private static readonly Dictionary<string, FieldSpec> QueueFields = BuildQueueFields();

        private static readonly Dictionary<string, string> SnapshotProperties =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Sequence"] = "System.UInt32"
            };
        private static readonly Dictionary<string, string> EmptyProperties =
            new Dictionary<string, string>(StringComparer.Ordinal);

        private static readonly Dictionary<string, string> SnapshotPhysical =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["<Sequence>k__BackingField"] = "System.UInt32",
                ["entries"] = EntryArrayType
            };

        private static readonly Dictionary<string, string> EntryPhysical = BuildEntryPhysical();
        private static readonly Dictionary<string, string> QueuePhysical =
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Id"] = "System.String",
                ["N"] = "System.Int32",
                ["Infinite"] = "System.Boolean",
                ["IsGratitudePointsCraft"] = "System.Boolean"
            };

        private static readonly Assembly RecordAssembly = typeof(CraftSnapshotWireProtocolVocabulary).Assembly;
        private static readonly Type SnapshotType = RecordAssembly.GetType(Namespace + ".CraftSnapshot", false);
        private static readonly Type CraftSyncType = RecordAssembly.GetType(Namespace + ".CraftSync", false);
        private static readonly Type EntryType = CraftSyncType?.GetNestedType("CraftStateEntry", BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly Type QueueType = CraftSyncType?.GetNestedType("CraftQueueEntry", BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly bool RuntimeRecordSetMatches = ValidateRuntimeRecordSet();

        internal static bool IsPayload(string payloadId) =>
            IsSnapshotPayload(payloadId) || IsEntryPayload(payloadId) || IsQueuePayload(payloadId);

        internal static bool IsExactLogicalField(string payloadId, string fieldName) =>
            FieldsFor(payloadId)?.ContainsKey(fieldName ?? string.Empty) == true;

        /// <summary>Validates the three exact records once, then uses the central cached verdicts.</summary>
        internal static bool EnsureAllCoverage() => RuntimeRecordSetMatches &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.CraftSnapshotPayloadId, SnapshotType) &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.CraftStateEntryPayloadId, EntryType) &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.CraftQueueEntryPayloadId, QueueType);

        internal static string[] GetExpectedPhysicalFields(string payloadId)
        {
            Dictionary<string, string> fields = PhysicalFieldsFor(payloadId);
            if (fields == null) return Array.Empty<string>();
            var names = new List<string>(fields.Keys);
            names.Sort(StringComparer.Ordinal);
            return names.ToArray();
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
                            "craft snapshot logical member is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }
            }

            foreach (KeyValuePair<string, FieldSpec> pair in expected)
            {
                if (!actual.TryGetValue(pair.Key, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, pair.Key, "the pinned craft record requires this exact logical member"));
                    continue;
                }

                FieldSpec spec = pair.Value;
                if (rule.Ownership != spec.Owner || rule.Lane != spec.Lane ||
                    rule.Disposition != spec.Disposition || !rule.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.CraftSnapshotWireField ||
                    !string.Equals(rule.AnchorName, pair.Key, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureToken, spec.Capture, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecToken, spec.Codec, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallToken, spec.Install, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureFile, spec.CaptureFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecFile, spec.CodecFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallFile, spec.InstallFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.SerializationCondition, spec.Condition, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payloadId, pair.Key,
                        "owner, lease lane, disposition, exact source roles, v4 participation or optional-field condition differs from the pinned craft vocabulary"));

                if (!string.IsNullOrEmpty(spec.NativeField))
                    diagnostics.AddRange(ValidateNativeMapping(payloadId, pair.Key,
                        StateFieldManifest.GetRules(StateFieldManifest.SerializableWgoPayloadId)));
                actual.Remove(pair.Key);
            }

            foreach (KeyValuePair<string, StateFieldRule> unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key,
                    "logical member is outside the exact v4 craft snapshot vocabulary"));
            return diagnostics.ToArray();
        }

        /// <summary>
        /// Corroborates route/context and craft data against an actual campaign
        /// SerializableWGO field. It never synthesizes a native owner row.
        /// </summary>
        internal static StateFieldDiagnostic[] ValidateNativeMapping(string payloadId, string fieldName,
            IList<StateFieldRule> nativeRules)
        {
            Dictionary<string, FieldSpec> fields = FieldsFor(payloadId);
            FieldSpec spec = null;
            if (fields != null) fields.TryGetValue(fieldName ?? string.Empty, out spec);
            if (spec == null || string.IsNullOrEmpty(spec.NativeField))
                return new[] { Diagnostic(payloadId, fieldName ?? string.Empty,
                    "field has no pinned SerializableWGO campaign-member correlation") };

            StateFieldRule matched = null;
            if (nativeRules != null)
            {
                for (int i = 0; i < nativeRules.Count; i++)
                {
                    StateFieldRule candidate = nativeRules[i];
                    if (candidate == null || !string.Equals(candidate.FieldName, spec.NativeField, StringComparison.Ordinal))
                        continue;
                    if (matched != null)
                        return new[] { Diagnostic(payloadId, fieldName,
                            "the native SerializableWGO member mapping is duplicated") };
                    matched = candidate;
                }
            }

            if (matched == null || matched.Ownership != StateOwnershipKind.Campaign ||
                matched.Lane != StateFieldLane.SharedCampaign ||
                matched.Disposition != StateFieldDisposition.InstallAuthoritative || !matched.Serialized ||
                matched.AnchorKind != StateFieldAnchor.RecordMember ||
                !string.Equals(matched.AnchorName, spec.NativeField, StringComparison.Ordinal))
                return new[] { Diagnostic(payloadId, fieldName,
                    "wire field no longer maps to the exact campaign SerializableWGO member " + spec.NativeField) };
            return Array.Empty<StateFieldDiagnostic>();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            Dictionary<string, FieldSpec> specs = FieldsFor(payloadId);
            if (specs == null) return diagnostics.ToArray();
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, string.Empty, "the exact craft snapshot record type is unavailable"));
                return diagnostics.ToArray();
            }

            bool root = IsSnapshotPayload(payloadId);
            string expectedName = root ? "CraftSnapshot" : IsEntryPayload(payloadId) ? "CraftStateEntry" : "CraftQueueEntry";
            if (recordType.Name != expectedName || recordType.Namespace != Namespace)
                diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                    "runtime type is not the pinned craft record named by this payload"));

            if (root)
            {
                if (!recordType.IsNotPublic || !recordType.IsClass || !recordType.IsSealed ||
                    recordType.BaseType != typeof(object))
                    diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                        "the snapshot root must be an internal sealed class directly based on object"));
            }
            else if (!IsExpectedNestedCraftType(recordType, expectedName) || !recordType.IsClass ||
                recordType.IsSealed || recordType.BaseType != typeof(object))
                diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                    "craft entry records must be the exact internal mutable nested class directly based on object"));

            Dictionary<string, string> physicalExpected = PhysicalFieldsFor(payloadId);
            var physical = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type current = recordType; current != null && current != typeof(object); current = current.BaseType)
            {
                foreach (FieldInfo field in current.GetFields(AllMembers | BindingFlags.DeclaredOnly))
                {
                    if (physical.ContainsKey(field.Name))
                        diagnostics.Add(Diagnostic(payloadId, field.Name,
                            "craft record declares or inherits a duplicate physical field"));
                    else physical.Add(field.Name, field);
                }
            }

            foreach (KeyValuePair<string, string> expected in physicalExpected)
            {
                if (!physical.TryGetValue(expected.Key, out FieldInfo field))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, expected.Key, "the exact craft physical field is missing"));
                    continue;
                }
                bool rootShape = root && field.IsPrivate && field.IsInitOnly;
                bool mutableEntryShape = !root && field.IsPublic && !field.IsInitOnly;
                if (field.IsStatic || !(rootShape || mutableEntryShape) ||
                    !PhysicalTypeMatches(payloadId, recordType, expected.Key, expected.Value, field.FieldType))
                    diagnostics.Add(Diagnostic(payloadId, expected.Key,
                        "craft field visibility, exact mutability or CLR type changed"));
            }
            foreach (KeyValuePair<string, FieldInfo> found in physical)
                if (!physicalExpected.ContainsKey(found.Key))
                    diagnostics.Add(Diagnostic(payloadId, found.Key,
                        "craft record contains an unclassified physical field"));

            ValidateProperties(payloadId, recordType, root, diagnostics);
            foreach (KeyValuePair<string, FieldSpec> pair in specs)
            {
                string expectedType = PhysicalTypeForLogical(payloadId, pair.Key);
                if (string.IsNullOrEmpty(expectedType) || !string.Equals(pair.Value.TypeName, expectedType, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payloadId, pair.Key,
                        "craft field vocabulary CLR type differs from its independent logical/physical declaration"));
            }
            return diagnostics.ToArray();
        }

        private static void ValidateProperties(string payloadId, Type recordType, bool root,
            List<StateFieldDiagnostic> diagnostics)
        {
            var expected = root ? SnapshotProperties : EmptyProperties;
            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(AllMembers))
            {
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(Diagnostic(payloadId, property.Name,
                        "craft record exposes a duplicate logical property"));
                else properties.Add(property.Name, property);
            }

            foreach (KeyValuePair<string, string> pair in expected)
            {
                if (!properties.TryGetValue(pair.Key, out PropertyInfo property))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, pair.Key, "the exact craft logical property is missing"));
                    continue;
                }
                if (!string.Equals(TypeSignature(property.PropertyType), pair.Value, StringComparison.Ordinal) ||
                    property.GetIndexParameters().Length != 0 || property.GetMethod == null ||
                    !property.GetMethod.IsPublic || property.GetMethod.IsStatic || property.SetMethod != null)
                    diagnostics.Add(Diagnostic(payloadId, pair.Key,
                        "craft logical property type or getter-only public shape changed"));
            }
            foreach (KeyValuePair<string, PropertyInfo> property in properties)
                if (!expected.ContainsKey(property.Key))
                    diagnostics.Add(Diagnostic(payloadId, property.Key,
                        "craft record has an unclassified logical property"));
        }

        private static bool ValidateRuntimeRecordSet()
        {
            if (SnapshotType == null || CraftSyncType == null || EntryType == null || QueueType == null ||
                !ReferenceEquals(EntryType.DeclaringType, CraftSyncType) ||
                !ReferenceEquals(QueueType.DeclaringType, CraftSyncType) ||
                ValidateRecordType(StateFieldManifest.CraftSnapshotPayloadId, SnapshotType).Length != 0 ||
                ValidateRecordType(StateFieldManifest.CraftStateEntryPayloadId, EntryType).Length != 0 ||
                ValidateRecordType(StateFieldManifest.CraftQueueEntryPayloadId, QueueType).Length != 0)
                return false;

            Type listType = typeof(IList<>).MakeGenericType(EntryType);
            ConstructorInfo constructor = SnapshotType.GetConstructor(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                null, new[] { typeof(uint), listType }, null);
            if (constructor == null || !constructor.IsAssembly) return false;
            MethodInfo getKey = EntryType.GetMethod("GetKey", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            return getKey != null && getKey.ReturnType == typeof(string) && !getKey.IsStatic &&
                getKey.GetParameters().Length == 0;
        }

        private static bool PhysicalTypeMatches(string payloadId, Type recordType,
            string fieldName, string expected, Type actual)
        {
            if (expected == EntryArrayType)
            {
                if (!actual.IsArray || actual.GetArrayRank() != 1 || actual != actual.GetElementType().MakeArrayType())
                    return false;
                return IsExpectedNestedCraftType(actual.GetElementType(), "CraftStateEntry") &&
                    ReferenceEquals(actual.GetElementType().DeclaringType, ResolveCraftSyncType(recordType));
            }
            if (expected == StringListType || expected == SingleListType)
            {
                if (!actual.IsGenericType || actual.GetGenericTypeDefinition() != typeof(List<>)) return false;
                return actual.GetGenericArguments()[0] == (expected == StringListType ? typeof(string) : typeof(float));
            }
            if (expected == QueueListType)
            {
                if (!actual.IsGenericType || actual.GetGenericTypeDefinition() != typeof(List<>)) return false;
                Type argument = actual.GetGenericArguments()[0];
                return IsExpectedNestedCraftType(argument, "CraftQueueEntry") &&
                    ReferenceEquals(argument.DeclaringType, ResolveCraftSyncType(recordType));
            }
            return string.Equals(TypeSignature(actual), expected, StringComparison.Ordinal);
        }

        private static bool IsExpectedNestedCraftType(Type type, string expectedName)
        {
            Type owner = type?.DeclaringType;
            return type != null && type.Name == expectedName && type.Namespace == Namespace &&
                type.IsNestedAssembly && owner != null && owner.Name == "CraftSync" && owner.Namespace == Namespace;
        }

        private static Type ResolveCraftSyncType(Type recordType) =>
            recordType?.Assembly.GetType(Namespace + ".CraftSync", false);

        private static string PhysicalTypeForLogical(string payloadId, string fieldName)
        {
            if (IsSnapshotPayload(payloadId))
                return fieldName == "Sequence" ? "System.UInt32" : fieldName == "Entries" ? EntryArrayType : string.Empty;
            Dictionary<string, string> fields = PhysicalFieldsFor(payloadId);
            return fields != null && fields.TryGetValue(fieldName ?? string.Empty, out string type) ? type : string.Empty;
        }

        private static string TypeSignature(Type type) => type?.FullName ?? string.Empty;

        private static StateFieldDiagnostic Diagnostic(string payloadId, string fieldName, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                payloadId, fieldName, message);

        private static Dictionary<string, FieldSpec> BuildSnapshotFields() =>
            new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["Sequence"] = Framing("System.UInt32", "Sequence = sequence;", "writer.Write(frozen.Sequence);",
                    null, SnapshotFile),
                ["Entries"] = Split(EntryArrayType, "entries = new CraftSync.CraftStateEntry[source.Count];",
                    "WriteEntry(writer, entries[i]);", "craft", SnapshotFile, CodecFile)
            };

        private static Dictionary<string, FieldSpec> BuildEntryFields() =>
            new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["UniqueId"] = Framing("System.Int64", "UniqueId = uniqueId,", "writer.Write(entry.UniqueId);", "unique_id"),
                ["ObjId"] = Framing("System.String", "ObjId = objectId ?? \"\",", "writer.Write(entry.ObjId);", "obj_id"),
                ["CustomTag"] = Framing("System.String", "CustomTag = tag ?? \"\",", "writer.Write(entry.CustomTag);", "custom_tag"),
                ["PosX"] = Framing("System.Single", "PosX = position.x,", "writer.Write(entry.PosX);", "position"),
                ["PosY"] = Framing("System.Single", "PosY = position.y,", "writer.Write(entry.PosY);", "position"),
                ["PosZ"] = Framing("System.Single", "PosZ = position.z,", "writer.Write(entry.PosZ);", "position"),
                ["Available"] = Projection("System.Boolean", "Available = available,", "writer.Write(entry.Available);", "available = entry.Available,", "craft"),
                ["IsCrafting"] = Projection("System.Boolean", "IsCrafting = wireCrafting,", "writer.Write(entry.IsCrafting);", "is_crafting = entry.IsCrafting,", "craft"),
                ["CurrentCraftId"] = Projection("System.String", "CurrentCraftId = wireCrafting ? currentCraftId ?? \"\" : \"\",", "writer.Write(entry.CurrentCraftId);", "cur_craft_id = entry.CurrentCraftId,", "craft"),
                ["CraftAmount"] = Projection("System.Int32", "CraftAmount = wireCrafting ? amount : 0,", "writer.Write(entry.CraftAmount);", "craft_amount = entry.CraftAmount,", "craft"),
                ["Progress"] = Projection("System.Single", "Progress = progress,", "writer.Write(entry.Progress);", "wgo.progress = Mathf.Clamp01(appliedProgress);", "item_data", installFile: ApplyFile),
                ["CurItemId"] = Projection("System.String", "CurItemId = currentItemValue == null ? \"\" : currentItemValue.Id ?? \"\",", "writer.Write(entry.CurItemId);", "cur_item_id = entry.CurItemId,", "craft"),
                ["CurItemDur"] = Projection("System.Single", "CurItemDur = currentItemValue == null ? 0f : currentItemValue.Durability,", "writer.Write(entry.CurItemDur);", "cur_item_dur = entry.CurItemDur,", "craft"),
                ["DurItemId"] = Projection("System.String", "DurItemId = durabilityItemValue == null ? \"\" : durabilityItemValue.Id ?? \"\",", "writer.Write(entry.DurItemId);", "dur_item_id = entry.DurItemId,", "craft"),
                ["DurItemDur"] = Projection("System.Single", "DurItemDur = durabilityItemValue == null ? 0f : durabilityItemValue.Durability,", "writer.Write(entry.DurItemDur);", "dur_item_dur = entry.DurItemDur,", "craft"),
                ["MultiqualityItemId"] = Projection("System.String", "MultiqualityItemId = qualityId ?? \"\",", "writer.Write(entry.MultiqualityItemId);", "multiquality_item_id = entry.MultiqualityItemId,", "craft"),
                ["HasMultiqualityResult"] = Projection("System.Boolean", "HasMultiqualityResult = quality != null,", "writer.Write(entry.HasMultiqualityResult);", "if (!entry.HasMultiqualityResult) return null;", "craft", installFile: ApplyFile),
                ["MultiqualityResultValueItems"] = Quality("MultiqualityResultValueItems = qualityItems,", "writer.Write(entry.MultiqualityResultValueItems);", "result.value_items = entry.MultiqualityResultValueItems;"),
                ["MultiqualityResultValuePerks"] = Quality("MultiqualityResultValuePerks = qualityPerks,", "writer.Write(entry.MultiqualityResultValuePerks);", "result.value_perks = entry.MultiqualityResultValuePerks;"),
                ["MultiqualityResultValueDifficulty"] = Quality("MultiqualityResultValueDifficulty = qualityDifficulty,", "writer.Write(entry.MultiqualityResultValueDifficulty);", "result.value_difficulty = entry.MultiqualityResultValueDifficulty;"),
                ["MultiqualityResultQp1"] = Quality("MultiqualityResultQp1 = qp1,", "writer.Write(entry.MultiqualityResultQp1);", "result.qp_1 = entry.MultiqualityResultQp1;"),
                ["MultiqualityResultQp2"] = Quality("MultiqualityResultQp2 = qp2,", "writer.Write(entry.MultiqualityResultQp2);", "result.qp_2 = entry.MultiqualityResultQp2;"),
                ["MultiqualityResultQp3"] = Quality("MultiqualityResultQp3 = qp3,", "writer.Write(entry.MultiqualityResultQp3);", "result.qp_3 = entry.MultiqualityResultQp3;"),
                ["LastCraftId"] = Projection("System.String", "LastCraftId = lastId ?? \"\",", "writer.Write(entry.LastCraftId);", "last_craft_id = entry.LastCraftId,", "craft"),
                ["LastCraftId2"] = Projection("System.String", "LastCraftId2 = lastId2 ?? \"\",", "writer.Write(entry.LastCraftId2);", "last_craft_id_2 = entry.LastCraftId2,", "craft"),
                ["CurLastCraftSlot"] = Projection("System.Int32", "CurLastCraftSlot = lastSlot,", "writer.Write(entry.CurLastCraftSlot);", "cur_last_craft_slot = entry.CurLastCraftSlot,", "craft"),
                ["IsGratitudeSpent"] = Projection("System.Boolean", "IsGratitudeSpent = available && gratitudeSpent,", "writer.Write(entry.IsGratitudeSpent);", "is_gratitude_points_spent_for_craft = entry.IsGratitudeSpent,", "craft"),
                ["IsCurrentCraftGratitude"] = Projection("System.Boolean", "IsCurrentCraftGratitude = currentGratitude,", "writer.Write(entry.IsCurrentCraftGratitude);", "wgo.is_current_craft_gratitude =\n                        entry.IsCurrentCraftGratitude;", "is_current_craft_gratitude", ApplyFile),
                ["WorkerIsPaused"] = RuntimeProjection("System.Boolean", "WorkerIsPaused = paused,", "writer.Write(entry.WorkerIsPaused);", "CraftNativeWorkerPause.TryWrite(craft, entry.WorkerIsPaused)"),
                ["OperationId"] = new FieldSpec("System.UInt64", StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedWorkstationProjection,
                    StateFieldDisposition.InstallAdmittedWorkstationProjection, "OperationId = published.IsCrafting ? JobOperationOf(",
                    "writer.Write(entry.OperationId);", "RememberRemoteJobOperation(prepared.Entry);",
                    PublishCaptureFile, CodecFile, PreparationFile),
                ["CurItemParamKeys"] = Projection(StringListType, "CurItemParamKeys = bodyKeys,", "writer.Write((ushort)entry.CurItemParamKeys.Count);", "RestoreBodyPartParameters(craft, entry, bodyPartHold)", "craft", ApplyFile),
                ["CurItemParamValues"] = Projection(SingleListType, "CurItemParamValues = bodyValues", "writer.Write(entry.CurItemParamValues[i]);", "RestoreBodyPartParameters(craft, entry, bodyPartHold)", "craft", ApplyFile),
                ["SpawnIncarnation"] = Framing("System.UInt32", "row.Entry.SpawnIncarnation = selection.CreationGeneration;",
                    "writer.Write(entry.SpawnIncarnation);", null, "Multiplayer/Gameplay/CraftSync.Baselines.cs"),
                ["Queue"] = Split(QueueListType, "Queue = wireQueue", "writer.Write((ushort)entry.Queue.Count);", "craft", CaptureFile, CodecFile)
            };

        private static Dictionary<string, FieldSpec> BuildQueueFields() =>
            new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["Id"] = Projection("System.String", "Id = item.id ?? \"\",", "writer.Write(item.Id);", "id = entries[i].Id,", "craft", installFile: ApplyFile),
                ["N"] = Projection("System.Int32", "N = item.n,", "writer.Write(item.N);", "n = entries[i].N,", "craft", installFile: ApplyFile),
                ["Infinite"] = Projection("System.Boolean", "Infinite = item.infinite,", "writer.Write(item.Infinite);", "infinite = entries[i].Infinite,", "craft", installFile: ApplyFile),
                ["IsGratitudePointsCraft"] = Projection("System.Boolean", "IsGratitudePointsCraft = item.is_gratitude_points_craft", "writer.Write(item.IsGratitudePointsCraft);", "is_gratitude_points_craft = entries[i].IsGratitudePointsCraft", "craft", installFile: ApplyFile)
            };

        private static Dictionary<string, string> BuildEntryPhysical() =>
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["UniqueId"] = "System.Int64", ["ObjId"] = "System.String", ["CustomTag"] = "System.String",
                ["PosX"] = "System.Single", ["PosY"] = "System.Single", ["PosZ"] = "System.Single",
                ["Available"] = "System.Boolean", ["IsCrafting"] = "System.Boolean", ["CurrentCraftId"] = "System.String",
                ["CraftAmount"] = "System.Int32", ["Progress"] = "System.Single", ["CurItemId"] = "System.String",
                ["CurItemDur"] = "System.Single", ["DurItemId"] = "System.String", ["DurItemDur"] = "System.Single",
                ["MultiqualityItemId"] = "System.String", ["HasMultiqualityResult"] = "System.Boolean",
                ["MultiqualityResultValueItems"] = "System.Single", ["MultiqualityResultValuePerks"] = "System.Single",
                ["MultiqualityResultValueDifficulty"] = "System.Single", ["MultiqualityResultQp1"] = "System.Single",
                ["MultiqualityResultQp2"] = "System.Single", ["MultiqualityResultQp3"] = "System.Single",
                ["LastCraftId"] = "System.String", ["LastCraftId2"] = "System.String", ["CurLastCraftSlot"] = "System.Int32",
                ["IsGratitudeSpent"] = "System.Boolean", ["IsCurrentCraftGratitude"] = "System.Boolean",
                ["WorkerIsPaused"] = "System.Boolean", ["OperationId"] = "System.UInt64", ["Queue"] = QueueListType,
                ["CurItemParamKeys"] = StringListType, ["CurItemParamValues"] = SingleListType,
                ["SpawnIncarnation"] = "System.UInt32"
            };

        private static FieldSpec Framing(string type, string capture, string codec,
            string nativeField, string captureFile = CaptureFile) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                StateFieldDisposition.ConsumeAsFraming, capture, codec, string.Empty,
                captureFile, CodecFile, string.Empty, nativeField: nativeField);

        private static FieldSpec Projection(string type, string capture, string codec, string install,
            string nativeField, string installFile = PreparationFile, string condition = "") =>
            new FieldSpec(type, StateOwnershipKind.Campaign, StateFieldLane.AdmittedWorkstationProjection,
                StateFieldDisposition.InstallAdmittedWorkstationProjection, capture, codec, install,
                CaptureFile, CodecFile, installFile, condition, nativeField);

        private static FieldSpec Quality(string capture, string codec, string install) =>
            Projection("System.Single", capture, codec, install, "craft", ApplyFile, "HasMultiqualityResult");

        private static FieldSpec RuntimeProjection(string type, string capture, string codec, string install) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedWorkstationProjection,
                StateFieldDisposition.InstallAdmittedWorkstationProjection, capture, codec, install,
                CaptureFile, CodecFile, ApplyFile);

        private static FieldSpec Split(string type, string capture, string codec, string nativeField,
            string captureFile, string codecFile) =>
            new FieldSpec(type, StateOwnershipKind.ContextualSplit, StateFieldLane.AdmittedWorkstationProjection,
                StateFieldDisposition.RecurseIntoChildren, capture, codec, string.Empty,
                captureFile, codecFile, string.Empty, nativeField: nativeField);

        private static Dictionary<string, FieldSpec> FieldsFor(string payloadId)
        {
            if (IsSnapshotPayload(payloadId)) return SnapshotFields;
            if (IsEntryPayload(payloadId)) return EntryFields;
            if (IsQueuePayload(payloadId)) return QueueFields;
            return null;
        }

        private static Dictionary<string, string> PhysicalFieldsFor(string payloadId)
        {
            if (IsSnapshotPayload(payloadId)) return SnapshotPhysical;
            if (IsEntryPayload(payloadId)) return EntryPhysical;
            if (IsQueuePayload(payloadId)) return QueuePhysical;
            return null;
        }

        private static bool IsSnapshotPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.CraftSnapshotPayloadId, StringComparison.OrdinalIgnoreCase);
        private static bool IsEntryPayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.CraftStateEntryPayloadId, StringComparison.OrdinalIgnoreCase);
        private static bool IsQueuePayload(string payloadId) =>
            string.Equals(payloadId?.Trim(), StateFieldManifest.CraftQueueEntryPayloadId, StringComparison.OrdinalIgnoreCase);

    }
}
