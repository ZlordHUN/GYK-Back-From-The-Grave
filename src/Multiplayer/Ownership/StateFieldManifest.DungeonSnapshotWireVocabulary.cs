using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent exact schema for the complete dungeon wire record tree.
    /// Count fields are derived from immutable arrays and serialized only as
    /// framing; this vocabulary does not certify queued transport delivery,
    /// native callback rollback, generated-floor behavior, or live multiplayer.
    /// </summary>
    internal static class DungeonSnapshotWireVocabulary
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
                TypeName = typeName; Owner = owner; Lane = lane; Disposition = disposition;
                CaptureToken = capture; CaptureFile = captureFile; CodecToken = codec;
                CodecFile = codecFile; InstallToken = install; InstallFile = installFile;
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

        private sealed class RecordSpec
        {
            internal RecordSpec(string payloadId, string typeName, Dictionary<string, FieldSpec> fields,
                Dictionary<string, string> properties, Dictionary<string, string> physical,
                string[] logicalNames, string accessor, string accessorReturnType)
            {
                PayloadId = payloadId; TypeName = typeName; Fields = fields;
                Properties = properties; Physical = physical; LogicalNames = logicalNames;
                Accessor = accessor; AccessorReturnType = accessorReturnType;
            }
            internal string PayloadId { get; }
            internal string TypeName { get; }
            internal Dictionary<string, FieldSpec> Fields { get; }
            internal Dictionary<string, string> Properties { get; }
            internal Dictionary<string, string> Physical { get; }
            internal string[] LogicalNames { get; }
            internal string Accessor { get; }
            internal string AccessorReturnType { get; }
        }

        private const string CodecFile = "Multiplayer/Progression/DungeonSnapshotCodec.cs";
        private const string StateFile = "Multiplayer/Progression/DungeonRegistryState.cs";
        private const string SyncFile = "Multiplayer/Progression/DungeonSync.cs";
        private static readonly RecordSpec ObjectSpec = BuildObjectSpec();
        private static readonly RecordSpec FloorSpec = BuildFloorSpec();
        private static readonly RecordSpec RegistrySpec = BuildRegistrySpec();

        // Deliberately resolve by name. Ownership-only manifest harnesses do
        // not link the codec record types and must still audit its vocabulary.
        private static readonly Type ObjectRecordType = typeof(DungeonSnapshotWireVocabulary).Assembly.GetType(
            "GraveyardKeeperCoop.Multiplayer.DungeonObjectSnapshot", false);
        private static readonly Type FloorRecordType = typeof(DungeonSnapshotWireVocabulary).Assembly.GetType(
            "GraveyardKeeperCoop.Multiplayer.DungeonFloorSnapshot", false);
        private static readonly Type RegistryRecordType = typeof(DungeonSnapshotWireVocabulary).Assembly.GetType(
            "GraveyardKeeperCoop.Multiplayer.DungeonRegistrySnapshot", false);

        internal static bool IsPayload(string payloadId) => SpecFor(payloadId) != null;

        internal static bool EnsureAllCoverage()
        {
            bool objectCovered = StateFieldRecordGuard.EnsureCoverage(
                StateFieldManifest.DungeonObjectSnapshotPayloadId, ObjectRecordType);
            bool floorCovered = StateFieldRecordGuard.EnsureCoverage(
                StateFieldManifest.DungeonFloorSnapshotPayloadId, FloorRecordType);
            bool registryCovered = StateFieldRecordGuard.EnsureCoverage(
                StateFieldManifest.DungeonRegistrySnapshotPayloadId, RegistryRecordType);
            return objectCovered && floorCovered && registryCovered;
        }

        internal static string[] GetExpectedPhysicalFields(string payloadId)
        {
            RecordSpec spec = SpecFor(payloadId);
            if (spec == null) return Array.Empty<string>();
            var fields = new List<string>(spec.Physical.Keys);
            fields.Sort(StringComparer.Ordinal);
            return fields.ToArray();
        }

        internal static bool IsExactLogicalField(string payloadId, string fieldName) =>
            SpecFor(payloadId)?.Fields.ContainsKey(fieldName ?? string.Empty) == true;

        internal static StateFieldDiagnostic[] ValidateManifest(string payloadId, IList<StateFieldRule> rules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            RecordSpec spec = SpecFor(payloadId);
            if (spec == null) return diagnostics.ToArray();
            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            if (rules != null)
            {
                for (int index = 0; index < rules.Count; index++)
                {
                    StateFieldRule rule = rules[index];
                    if (rule == null || string.IsNullOrEmpty(rule.FieldName)) continue;
                    if (actual.ContainsKey(rule.FieldName))
                        diagnostics.Add(Diagnostic(payloadId, rule.FieldName,
                            "dungeon snapshot logical member is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }
            }
            foreach (string name in spec.LogicalNames)
            {
                if (!spec.Fields.TryGetValue(name, out FieldSpec expected))
                {
                    diagnostics.Add(Diagnostic(payloadId, name,
                        "the independent dungeon vocabulary has no pinned role mapping for this logical member"));
                    continue;
                }
                if (!actual.TryGetValue(name, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, name, "the pinned dungeon wire record requires this logical member"));
                    continue;
                }
                if (rule.Ownership != expected.Owner || rule.Lane != expected.Lane ||
                    rule.Disposition != expected.Disposition || !rule.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.DungeonSnapshotWireField ||
                    !string.Equals(rule.AnchorName, name, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureToken, expected.CaptureToken, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureFile, expected.CaptureFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecToken, expected.CodecToken, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecFile, expected.CodecFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallToken, expected.InstallToken, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallFile, expected.InstallFile, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payloadId, name,
                        "owner, lane, disposition or actual capture/codec/install site differs from the pinned dungeon vocabulary"));
                actual.Remove(name);
            }
            foreach (KeyValuePair<string, StateFieldRule> unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key,
                    "logical member is outside the pinned dungeon snapshot vocabulary"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            RecordSpec spec = SpecFor(payloadId);
            if (spec == null) return diagnostics.ToArray();
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, spec.TypeName, "the dungeon snapshot wire-record type is unavailable"));
                return diagnostics.ToArray();
            }
            if (recordType.Name != spec.TypeName ||
                recordType.Namespace != "GraveyardKeeperCoop.Multiplayer" ||
                !recordType.IsNotPublic || !recordType.IsSealed || recordType.BaseType != typeof(object))
                diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                    "runtime type is not the pinned internal sealed dungeon snapshot record"));

            foreach (string name in spec.LogicalNames)
            {
                if (!spec.Fields.TryGetValue(name, out FieldSpec field))
                    diagnostics.Add(Diagnostic(payloadId, name,
                        "the dungeon mapping table is missing a member required by the independent schema"));
                else if (spec.Properties.TryGetValue(name, out string propertyType) &&
                    !string.Equals(field.TypeName, propertyType, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payloadId, name,
                        "the dungeon mapping-table type differs from the independent getter schema"));
                else if (!spec.Properties.ContainsKey(name))
                {
                    string physicalArray = name == "Objects" ? "objects" : name == "Floors" ? "floors" : null;
                    if (physicalArray == null || !spec.Physical.TryGetValue(physicalArray, out string arrayType) ||
                        !string.Equals(field.TypeName, arrayType, StringComparison.Ordinal))
                        diagnostics.Add(Diagnostic(payloadId, name,
                            "the dungeon recursive array mapping differs from its independently pinned physical array type"));
                }
            }
            foreach (string name in spec.Fields.Keys)
                if (Array.IndexOf(spec.LogicalNames, name) < 0)
                    diagnostics.Add(Diagnostic(payloadId, name,
                        "the dungeon mapping table contains a member outside the independent schema"));

            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(AllInstance))
            {
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(Diagnostic(payloadId, property.Name,
                        "the dungeon record declares a duplicate logical property"));
                else properties.Add(property.Name, property);
            }
            foreach (KeyValuePair<string, string> expected in spec.Properties)
            {
                if (!properties.TryGetValue(expected.Key, out PropertyInfo property))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, expected.Key, "the pinned dungeon logical property is missing"));
                    continue;
                }
                if (!string.Equals(TypeSignature(property.PropertyType), expected.Value, StringComparison.Ordinal) ||
                    property.GetIndexParameters().Length != 0 || property.GetMethod == null ||
                    !property.GetMethod.IsPublic || property.GetMethod.IsStatic || property.SetMethod != null)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, expected.Key,
                        "the dungeon property type or public getter-only shape changed"));
            }
            foreach (KeyValuePair<string, PropertyInfo> property in properties)
                if (!spec.Properties.ContainsKey(property.Key))
                    diagnostics.Add(Diagnostic(payloadId, property.Key,
                        "the dungeon record has an unclassified logical property"));

            var physical = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type current = recordType; current != null && current != typeof(object); current = current.BaseType)
                foreach (FieldInfo field in current.GetFields(DeclaredInstance))
                    if (physical.ContainsKey(field.Name))
                        diagnostics.Add(Diagnostic(payloadId, field.Name,
                            "the dungeon record shadows an inherited or declared field"));
                    else physical.Add(field.Name, field);
            foreach (KeyValuePair<string, string> expected in spec.Physical)
            {
                if (!physical.TryGetValue(expected.Key, out FieldInfo field))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, expected.Key, "the exact dungeon backing field is missing"));
                    continue;
                }
                if (!field.IsPrivate || field.IsStatic || !field.IsInitOnly ||
                    !string.Equals(TypeSignature(field.FieldType), expected.Value, StringComparison.Ordinal))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payloadId, expected.Key,
                        "dungeon backing-field name, private visibility, readonly status or CLR type changed"));
            }
            foreach (KeyValuePair<string, FieldInfo> field in physical)
                if (!spec.Physical.ContainsKey(field.Key))
                    diagnostics.Add(Diagnostic(payloadId, field.Key,
                        "the dungeon record has an unclassified physical field"));

            if (!string.IsNullOrEmpty(spec.Accessor)) ValidateAccessor(spec, recordType, diagnostics);
            else
                foreach (MethodInfo method in recordType.GetMethods(DeclaredInstance))
                    if (!method.IsSpecialName)
                        diagnostics.Add(Diagnostic(payloadId, method.Name,
                            "the dungeon object record has an unclassified declared method"));
            return diagnostics.ToArray();
        }

        private static void ValidateAccessor(RecordSpec spec, Type recordType,
            List<StateFieldDiagnostic> diagnostics)
        {
            MethodInfo[] methods = recordType.GetMethods(DeclaredInstance);
            MethodInfo[] accessors = Array.FindAll(methods, method => method.Name == spec.Accessor);
            if (accessors.Length != 1 || accessors[0].IsStatic || !accessors[0].IsPublic ||
                accessors[0].ReturnType.FullName != spec.AccessorReturnType ||
                accessors[0].GetParameters().Length != 1 ||
                accessors[0].GetParameters()[0].ParameterType != typeof(int))
                diagnostics.Add(Diagnostic(spec.PayloadId, spec.Accessor,
                    "the exact public indexed immutable child accessor is required"));
            foreach (MethodInfo method in methods)
                if (!method.IsSpecialName && method.Name != spec.Accessor)
                    diagnostics.Add(Diagnostic(spec.PayloadId, method.Name,
                        "the dungeon record has an unclassified declared method"));
        }

        private static RecordSpec BuildObjectSpec()
        {
            var fields = new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["Name"] = Campaign("System.String", "item.name, item.local_position.x,", "WriteName(writer, row.Name);", "native.name = item.Name;", StateFile, CodecFile, StateFile),
                ["X"] = Campaign("System.Single", "item.local_position.x,", "writer.Write(row.X);", "native.local_position = new Vector2(item.X, item.Y);", StateFile, CodecFile, StateFile),
                ["Y"] = Campaign("System.Single", "item.local_position.y,", "writer.Write(row.Y);", "native.local_position = new Vector2(item.X, item.Y);", StateFile, CodecFile, StateFile),
                ["Type"] = Campaign("System.Byte", "(byte)item.type, alive", "writer.Write(row.Type);", "native.type = (SavedDungeonObject.SavedDungeonObjectType)item.Type;", StateFile, CodecFile, StateFile),
                ["MobAlive"] = Campaign("System.Boolean", "(byte)item.type, alive", "writer.Write(row.MobAlive ? (byte)1 : (byte)0);", "native.mob_is_alive = item.MobAlive;", StateFile, CodecFile, StateFile)
            };
            var properties = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Name"] = "System.String", ["X"] = "System.Single", ["Y"] = "System.Single",
                ["Type"] = "System.Byte", ["MobAlive"] = "System.Boolean"
            };
            var physical = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["<Name>k__BackingField"] = "System.String", ["<X>k__BackingField"] = "System.Single",
                ["<Y>k__BackingField"] = "System.Single", ["<Type>k__BackingField"] = "System.Byte",
                ["<MobAlive>k__BackingField"] = "System.Boolean"
            };
            return new RecordSpec(StateFieldManifest.DungeonObjectSnapshotPayloadId,
                "DungeonObjectSnapshot", fields, properties, physical,
                new[] { "Name", "X", "Y", "Type", "MobAlive" }, null, null);
        }

        private static RecordSpec BuildFloorSpec()
        {
            var fields = new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["IsEmpty"] = Campaign("System.Boolean", "row.is_empty, row.dungeon_preset_name,", "writer.Write(floor.IsEmpty ? (byte)1 : (byte)0);", "row.is_empty = floor.IsEmpty;", StateFile, CodecFile, StateFile),
                ["PresetName"] = Campaign("System.String", "row.dungeon_preset_name,", "WriteName(writer, floor.PresetName);", "row.dungeon_preset_name = floor.PresetName;", StateFile, CodecFile, StateFile),
                ["Seed"] = Campaign("System.Int32", "row.seed, row.random_calls_count,", "writer.Write(floor.Seed);", "row.seed = floor.Seed;", StateFile, CodecFile, StateFile),
                ["RandomCallsCount"] = Campaign("System.Int32", "row.random_calls_count,", "writer.Write(floor.RandomCallsCount);", "row.random_calls_count = floor.RandomCallsCount;", StateFile, CodecFile, StateFile),
                ["IsCompleted"] = Campaign("System.Boolean", "row.is_completed, objects);", "writer.Write(floor.IsCompleted ? (byte)1 : (byte)0);", "row.is_completed = floor.IsCompleted;", StateFile, CodecFile, StateFile),
                ["Count"] = Derived("System.Int32", "public int Count => objects.Length;", "writer.Write((ushort)floor.Count);", CodecFile, CodecFile),
                ["Objects"] = Recurse("GraveyardKeeperCoop.Multiplayer.DungeonObjectSnapshot[]", "objects[index] = source[index];", "var row = floor.GetObject(objectIndex);", CodecFile, CodecFile)
            };
            var properties = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["IsEmpty"] = "System.Boolean", ["PresetName"] = "System.String", ["Seed"] = "System.Int32",
                ["RandomCallsCount"] = "System.Int32", ["IsCompleted"] = "System.Boolean",
                ["Count"] = "System.Int32"
            };
            var physical = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["<IsEmpty>k__BackingField"] = "System.Boolean", ["<PresetName>k__BackingField"] = "System.String",
                ["<Seed>k__BackingField"] = "System.Int32", ["<RandomCallsCount>k__BackingField"] = "System.Int32",
                ["<IsCompleted>k__BackingField"] = "System.Boolean", ["objects"] = "GraveyardKeeperCoop.Multiplayer.DungeonObjectSnapshot[]"
            };
            return new RecordSpec(StateFieldManifest.DungeonFloorSnapshotPayloadId,
                "DungeonFloorSnapshot", fields, properties, physical,
                new[] { "IsEmpty", "PresetName", "Seed", "RandomCallsCount", "IsCompleted", "Count", "Objects" },
                "GetObject", "GraveyardKeeperCoop.Multiplayer.DungeonObjectSnapshot");
        }

        private static RecordSpec BuildRegistrySpec()
        {
            var fields = new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["LobbyId"] = Framing("System.UInt64", "DungeonSnapshotCodec.TryEncode(binding.LobbyId, binding.HostSteamId, binding.Epoch,", "writer.Write(lobby);", SyncFile),
                ["HostSteamId"] = Framing("System.UInt64", "DungeonSnapshotCodec.TryEncode(binding.LobbyId, binding.HostSteamId, binding.Epoch,", "writer.Write(host);", SyncFile),
                ["Epoch"] = Framing("System.UInt64", "DungeonSnapshotCodec.TryEncode(binding.LobbyId, binding.HostSteamId, binding.Epoch,", "writer.Write(epoch);", SyncFile),
                ["Sequence"] = Framing("System.UInt64", "lastSentSequence + 1, capture.GlobalSeed, capture.SavedGlobalSeed,", "writer.Write(sequence);", SyncFile),
                ["GlobalSeed"] = Campaign("System.Int32", "int globalSeed = save.dungeon_seed;", "writer.Write(globalSeed);", "offer.Target.Save.dungeon_seed = offer.Snapshot.GlobalSeed;", StateFile, CodecFile, SyncFile),
                ["SavedGlobalSeed"] = Campaign("System.Int32", "int savedGlobalSeed = (int)SeedField.GetValue(registry);", "writer.Write(savedGlobalSeed);", "SeedField.SetValue(result, snapshot.SavedGlobalSeed);", StateFile, CodecFile, StateFile),
                ["Count"] = Derived("System.Int32", "public int Count => floors.Length;", "writer.Write((ushort)frozen.Length);", CodecFile, CodecFile),
                ["Floors"] = Recurse("GraveyardKeeperCoop.Multiplayer.DungeonFloorSnapshot[]", "Floors = new ReadOnlyCollection<DungeonFloorSnapshot>(floors);", "var floor = floors[floorIndex];", StateFile, CodecFile)
            };
            var properties = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["LobbyId"] = "System.UInt64", ["HostSteamId"] = "System.UInt64", ["Epoch"] = "System.UInt64",
                ["Sequence"] = "System.UInt64", ["GlobalSeed"] = "System.Int32", ["SavedGlobalSeed"] = "System.Int32",
                ["Count"] = "System.Int32"
            };
            var physical = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["<LobbyId>k__BackingField"] = "System.UInt64", ["<HostSteamId>k__BackingField"] = "System.UInt64",
                ["<Epoch>k__BackingField"] = "System.UInt64", ["<Sequence>k__BackingField"] = "System.UInt64",
                ["<GlobalSeed>k__BackingField"] = "System.Int32", ["<SavedGlobalSeed>k__BackingField"] = "System.Int32",
                ["floors"] = "GraveyardKeeperCoop.Multiplayer.DungeonFloorSnapshot[]"
            };
            return new RecordSpec(StateFieldManifest.DungeonRegistrySnapshotPayloadId,
                "DungeonRegistrySnapshot", fields, properties, physical,
                new[] { "LobbyId", "HostSteamId", "Epoch", "Sequence", "GlobalSeed", "SavedGlobalSeed", "Count", "Floors" },
                "GetFloor", "GraveyardKeeperCoop.Multiplayer.DungeonFloorSnapshot");
        }

        private static FieldSpec Campaign(string type, string capture, string codec, string install,
            string captureFile, string codecFile, string installFile) => new FieldSpec(type,
                StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                StateFieldDisposition.InstallAuthoritative, capture, captureFile, codec, codecFile, install, installFile);

        private static FieldSpec Framing(string type, string capture, string codec, string captureFile) => new FieldSpec(type,
            StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
            StateFieldDisposition.ConsumeAsFraming, capture, captureFile, codec, CodecFile, string.Empty, string.Empty);

        private static FieldSpec Derived(string type, string capture, string codec,
            string captureFile, string codecFile) => new FieldSpec(type,
                StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                StateFieldDisposition.RecomputeLocally, capture, captureFile, codec, codecFile, string.Empty, string.Empty);

        private static FieldSpec Recurse(string type, string capture, string codec,
            string captureFile, string codecFile) => new FieldSpec(type,
                StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                StateFieldDisposition.RecurseIntoChildren, capture, captureFile, codec, codecFile, string.Empty, string.Empty);

        private static RecordSpec SpecFor(string payloadId)
        {
            string payload = payloadId?.Trim();
            if (string.Equals(payload, StateFieldManifest.DungeonObjectSnapshotPayloadId, StringComparison.OrdinalIgnoreCase)) return ObjectSpec;
            if (string.Equals(payload, StateFieldManifest.DungeonFloorSnapshotPayloadId, StringComparison.OrdinalIgnoreCase)) return FloorSpec;
            if (string.Equals(payload, StateFieldManifest.DungeonRegistrySnapshotPayloadId, StringComparison.OrdinalIgnoreCase)) return RegistrySpec;
            return null;
        }

        private static string LogicalType(RecordSpec spec, string fieldName) =>
            spec.Properties.TryGetValue(fieldName, out string type) ? type : string.Empty;

        private static StateFieldDiagnostic Diagnostic(string payload, string field, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch, payload, field, message);

        private static string TypeSignature(Type type)
        {
            if (type.IsArray) return TypeSignature(type.GetElementType()) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
            return type.FullName ?? type.Name;
        }
    }
}
