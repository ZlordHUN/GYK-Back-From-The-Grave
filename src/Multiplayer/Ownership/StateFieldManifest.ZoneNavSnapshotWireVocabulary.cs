using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent field/CLR vocabulary for the legacy v3 ZoneNav snapshot.
    /// It pins three detached immutable record shapes and the two narrowly
    /// admitted live-session/projection lanes; it does not claim durable
    /// WorldZone collider storage, delivery, callback rollback, or live play.
    /// </summary>
    internal static class ZoneNavSnapshotWireProtocolVocabulary
    {
        private const BindingFlags InstanceDeclared = BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags AllDeclared = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags AllMembers = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const string Namespace = "GraveyardKeeperCoop.Multiplayer";
        private const string CodecFile = "Multiplayer/World/ZoneNavSnapshotCodec.cs";
        private const string StateFile = "Multiplayer/World/ZoneNavSnapshotState.cs";
        private const string ProjectionFile = "Multiplayer/World/ZoneNavSnapshotProjection.cs";
        private const string SyncFile = "Multiplayer/World/ZoneNavSync.Snapshots.cs";
        private const string EntryType = Namespace + ".ZoneNavPointSnapshot";
        private const string WorldZoneType = Namespace + ".ZoneNavWorldZoneSnapshot";

        private sealed class FieldSpec
        {
            internal FieldSpec(string type, StateOwnershipKind owner, StateFieldLane lane,
                StateFieldDisposition disposition, string capture, string captureFile,
                string codec, string codecFile, string install, string installFile,
                string nativePayload = null, string nativeField = null)
            {
                Type = type; Owner = owner; Lane = lane; Disposition = disposition;
                Capture = capture; CaptureFile = captureFile; Codec = codec; CodecFile = codecFile;
                Install = install; InstallFile = installFile;
                NativePayload = nativePayload; NativeField = nativeField;
            }
            internal string Type { get; }
            internal StateOwnershipKind Owner { get; }
            internal StateFieldLane Lane { get; }
            internal StateFieldDisposition Disposition { get; }
            internal string Capture { get; }
            internal string CaptureFile { get; }
            internal string Codec { get; }
            internal string CodecFile { get; }
            internal string Install { get; }
            internal string InstallFile { get; }
            internal string NativePayload { get; }
            internal string NativeField { get; }
        }

        private sealed class RecordSpec
        {
            internal RecordSpec(string typeName, Dictionary<string, FieldSpec> fields,
                Dictionary<string, string> properties, Dictionary<string, string> physical,
                string[] names)
            { TypeName = typeName; Fields = fields; Properties = properties; Physical = physical; Names = names; }
            internal string TypeName { get; }
            internal Dictionary<string, FieldSpec> Fields { get; }
            internal Dictionary<string, string> Properties { get; }
            internal Dictionary<string, string> Physical { get; }
            internal string[] Names { get; }
        }

        private static readonly RecordSpec SnapshotSpec = BuildSnapshotSpec();
        private static readonly RecordSpec PointSpec = BuildPointSpec();
        private static readonly RecordSpec WorldZoneSpec = BuildWorldZoneSpec();
        private static readonly Assembly RecordAssembly = typeof(ZoneNavSnapshotWireProtocolVocabulary).Assembly;
        private static readonly Type SnapshotType = RecordAssembly.GetType(Namespace + ".ZoneNavSnapshot", false);
        private static readonly Type PointType = RecordAssembly.GetType(Namespace + ".ZoneNavPointSnapshot", false);
        private static readonly Type WorldZoneRecordType = RecordAssembly.GetType(Namespace + ".ZoneNavWorldZoneSnapshot", false);
        private static readonly bool RuntimeRecordSetMatches = ValidateRuntimeRecordSet();

        internal static bool IsPayload(string payloadId) => SpecFor(payloadId) != null;

        internal static bool IsExactLogicalField(string payloadId, string fieldName) =>
            SpecFor(payloadId)?.Fields.ContainsKey(fieldName ?? string.Empty) == true;

        internal static bool IsExactNavigationProjectionField(string payloadId, string fieldName) =>
            (payloadId == StateFieldManifest.ZoneNavSnapshotPayloadId && fieldName == "WorldZones") ||
            (payloadId == StateFieldManifest.ZoneNavWorldZonePayloadId &&
             (fieldName == "CachedColliders" || fieldName == "RootColliders"));

        internal static bool EnsureAllCoverage() => RuntimeRecordSetMatches &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.ZoneNavSnapshotPayloadId, SnapshotType) &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.ZoneNavPointPayloadId, PointType) &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.ZoneNavWorldZonePayloadId, WorldZoneRecordType);

        internal static bool EnsurePointCoverage() => PointType != null &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.ZoneNavPointPayloadId, PointType);

        internal static bool EnsureWorldZoneCoverage() => WorldZoneRecordType != null &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.ZoneNavWorldZonePayloadId, WorldZoneRecordType);

        internal static string[] GetExpectedPhysicalFields(string payloadId)
        {
            RecordSpec spec = SpecFor(payloadId);
            if (spec == null) return Array.Empty<string>();
            var fields = new List<string>(spec.Physical.Keys);
            fields.Sort(StringComparer.Ordinal);
            return fields.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateManifest(string payloadId, IList<StateFieldRule> rules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            RecordSpec spec = SpecFor(payloadId);
            if (spec == null) return diagnostics.ToArray();
            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            if (rules != null)
                for (int i = 0; i < rules.Count; i++)
                {
                    StateFieldRule rule = rules[i];
                    if (rule == null || string.IsNullOrEmpty(rule.FieldName)) continue;
                    if (actual.ContainsKey(rule.FieldName))
                        diagnostics.Add(Diagnostic(payloadId, rule.FieldName, "logical navigation field is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }

            foreach (string name in spec.Names)
            {
                if (!spec.Fields.TryGetValue(name, out FieldSpec expected))
                {
                    diagnostics.Add(Diagnostic(payloadId, name, "independent navigation vocabulary is missing a field mapping"));
                    continue;
                }
                if (!actual.TryGetValue(name, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, name, "pinned ZoneNav record requires this exact field"));
                    continue;
                }
                if (rule.Ownership != expected.Owner || rule.Lane != expected.Lane ||
                    rule.Disposition != expected.Disposition || !rule.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.ZoneNavSnapshotWireField || rule.AnchorName != name ||
                    rule.CaptureToken != expected.Capture || rule.CaptureFile != expected.CaptureFile ||
                    rule.CodecToken != expected.Codec || rule.CodecFile != expected.CodecFile ||
                    rule.InstallToken != expected.Install || rule.InstallFile != expected.InstallFile ||
                    !string.IsNullOrEmpty(rule.SerializationCondition))
                    diagnostics.Add(Diagnostic(payloadId, name,
                        "ownership, role sites, field shape, serialization, or admitted-lane mapping differs from the pinned ZoneNav contract"));
                if (!string.IsNullOrEmpty(expected.NativePayload))
                    diagnostics.AddRange(ValidateNativeMapping(payloadId, name, StateFieldManifest.GetRules(expected.NativePayload)));
                if (payloadId == StateFieldManifest.ZoneNavSnapshotPayloadId &&
                    (name == "TeleportLocked" || name == "TeleportLockParam") &&
                    StateOwnershipPolicy.ClassifyPlayerGameResParameter(name == "TeleportLocked" ? "lock_tp" : "lock_tp_param").Ownership != StateOwnershipKind.SessionRuntime)
                    diagnostics.Add(Diagnostic(payloadId, name, "native navigation lock parameter is no longer session-owned"));
                actual.Remove(name);
            }
            foreach (KeyValuePair<string, StateFieldRule> item in actual)
                diagnostics.Add(Diagnostic(payloadId, item.Key, "logical field is outside the pinned ZoneNav record"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateNativeMapping(string payloadId, string fieldName,
            IList<StateFieldRule> nativeRules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            FieldSpec spec = null;
            RecordSpec record = SpecFor(payloadId);
            if (record != null) record.Fields.TryGetValue(fieldName ?? string.Empty, out spec);
            if (spec == null || string.IsNullOrEmpty(spec.NativePayload))
            {
                diagnostics.Add(Diagnostic(payloadId, fieldName ?? string.Empty,
                    "field has no pinned native navigation-save correlation"));
                return diagnostics.ToArray();
            }
            StateFieldRule match = null;
            if (nativeRules != null)
                for (int i = 0; i < nativeRules.Count; i++)
                {
                    StateFieldRule candidate = nativeRules[i];
                    if (candidate == null || candidate.FieldName != spec.NativeField) continue;
                    if (match != null)
                    {
                        diagnostics.Add(Diagnostic(payloadId, fieldName, "native navigation mapping is duplicated"));
                        return diagnostics.ToArray();
                    }
                    match = candidate;
                }
            if (match == null || match.Ownership != StateOwnershipKind.Campaign ||
                match.Lane != StateFieldLane.SharedCampaign ||
                match.Disposition != StateFieldDisposition.InstallAuthoritative || !match.Serialized ||
                match.AnchorName != spec.NativeField ||
                match.AnchorKind != (spec.NativePayload == StateFieldManifest.CampaignSavePayloadId
                    ? StateFieldAnchor.CampaignSaveField : StateFieldAnchor.RecordMember))
                diagnostics.Add(Diagnostic(payloadId, fieldName,
                    "wire field no longer corroborates the exact shared native field " + spec.NativePayload + "." + spec.NativeField));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> readSource)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (readSource == null)
            {
                diagnostics.Add(Diagnostic(StateFieldManifest.ZoneNavSnapshotPayloadId, string.Empty,
                    "source reader is unavailable"));
                return diagnostics.ToArray();
            }
            ValidateSources(StateFieldManifest.ZoneNavSnapshotPayloadId, SnapshotSpec, readSource, diagnostics);
            ValidateSources(StateFieldManifest.ZoneNavPointPayloadId, PointSpec, readSource, diagnostics);
            ValidateSources(StateFieldManifest.ZoneNavWorldZonePayloadId, WorldZoneSpec, readSource, diagnostics);
            CheckSource(StateFieldManifest.ZoneNavSnapshotPayloadId, "KnownZones", StateFile,
                "Zones = Save?.known_world_zones;", "native campaign capture", readSource, diagnostics);
            CheckSource(StateFieldManifest.ZoneNavPointPayloadId, "Enabled", StateFile,
                "enabled[i] = gameObjects[i].activeSelf;", "native point capture", readSource, diagnostics);
            CheckSource(StateFieldManifest.ZoneNavPointPayloadId, "Enabled", StateFile,
                "targets.Add(new ZoneNavPointTarget(pointItems[targetIndex], targetObject, point.Enabled));", "prepared point target mapping", readSource, diagnostics);
            CheckSource(StateFieldManifest.ZoneNavSnapshotPayloadId, "TeleportLocked", StateFile,
                "Same(parameterTypes[i], \"lock_tp\")", "native session-lock capture", readSource, diagnostics);
            CheckSource(StateFieldManifest.ZoneNavSnapshotPayloadId, "TeleportLockParam", StateFile,
                "Same(parameterTypes[i], \"lock_tp_param\")", "native session-lock capture", readSource, diagnostics);
            CheckSource(StateFieldManifest.ZoneNavWorldZonePayloadId, "CachedColliders", "Multiplayer/World/WorldZoneSnapshotState.cs",
                "cachedValues[j] = collider.InitialEnabled;", "native WorldZone capture", readSource, diagnostics);
            CheckSource(StateFieldManifest.ZoneNavWorldZonePayloadId, "RootColliders", "Multiplayer/World/WorldZoneSnapshotState.cs",
                "rootValues[j] = collider.InitialEnabled;", "native root-collider capture", readSource, diagnostics);
            CheckSource(StateFieldManifest.ZoneNavWorldZonePayloadId, "Id", "Multiplayer/World/WorldZoneSnapshotState.cs",
                "new Row(zone, gameObject, path, zone.id, cache, cached, rootSet, hash)", "native target identity", readSource, diagnostics);
            CheckSource(StateFieldManifest.ZoneNavWorldZonePayloadId, "CachedColliders", "Multiplayer/World/WorldZoneSnapshotState.cs",
                "AddTargets(row.Cached, offer.CachedColliders, desired, targets)", "cached collider target mapping", readSource, diagnostics);
            CheckSource(StateFieldManifest.ZoneNavWorldZonePayloadId, "RootColliders", "Multiplayer/World/WorldZoneSnapshotState.cs",
                "AddTargets(row.RootSet.Items, offer.RootColliders, desired, targets)", "root collider target mapping", readSource, diagnostics);
            CheckSource(StateFieldManifest.ZoneNavWorldZonePayloadId, "Members", "Multiplayer/World/WorldZoneSnapshotState.cs",
                "CaptureMembers(zone)", "native WorldZone member capture", readSource, diagnostics);
            CheckSource(StateFieldManifest.ZoneNavWorldZonePayloadId, "Members", "Multiplayer/World/ZoneNavSync.WorldZoneMembership.cs",
                "ZoneMemberListField.SetValue(zones[z], members);", "native member list install", readSource, diagnostics);
            CheckSource(StateFieldManifest.ZoneNavPointPayloadId, "Enabled", CodecFile,
                "if (point.Enabled) bits[i >> 3] |= (byte)(1 << (i & 7));", "indexed point codec", readSource, diagnostics);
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
                    payloadId, spec.TypeName, "the pinned ZoneNav wire-record type is unavailable"));
                return diagnostics.ToArray();
            }
            if (recordType.Name != spec.TypeName || recordType.Namespace != Namespace ||
                !recordType.IsNotPublic || !recordType.IsSealed || recordType.BaseType != typeof(object) ||
                recordType.IsNested)
                diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                    "runtime type is not the exact internal sealed ZoneNav record"));

            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(AllMembers))
                if (properties.ContainsKey(property.Name))
                    diagnostics.Add(Diagnostic(payloadId, property.Name, "record exposes duplicate logical properties"));
                else properties.Add(property.Name, property);
            foreach (KeyValuePair<string, string> expected in spec.Properties)
            {
                if (!properties.TryGetValue(expected.Key, out PropertyInfo property))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, expected.Key, "the exact ZoneNav logical property is missing"));
                    continue;
                }
                if (!TypeMatches(property.PropertyType, expected.Value, recordType) || property.GetIndexParameters().Length != 0 ||
                    property.GetMethod == null || !property.GetMethod.IsPublic || property.GetMethod.IsStatic || property.SetMethod != null)
                    diagnostics.Add(Diagnostic(payloadId, expected.Key,
                        "logical property type or public non-settable getter shape changed"));
            }
            foreach (KeyValuePair<string, PropertyInfo> found in properties)
                if (!spec.Properties.ContainsKey(found.Key))
                    diagnostics.Add(Diagnostic(payloadId, found.Key, "record contains an unclassified logical property"));

            var physical = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            foreach (FieldInfo field in recordType.GetFields(AllDeclared))
                if (physical.ContainsKey(field.Name))
                    diagnostics.Add(Diagnostic(payloadId, field.Name, "record contains duplicate physical fields"));
                else physical.Add(field.Name, field);
            foreach (KeyValuePair<string, string> expected in spec.Physical)
            {
                if (!physical.TryGetValue(expected.Key, out FieldInfo field))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, expected.Key, "the exact readonly physical backing field is missing"));
                    continue;
                }
                if (!field.IsPrivate || field.IsStatic || !field.IsInitOnly ||
                    !TypeMatches(field.FieldType, expected.Value, recordType))
                    diagnostics.Add(Diagnostic(payloadId, expected.Key,
                        "physical field visibility, readonly status, or exact CLR type changed"));
            }
            foreach (KeyValuePair<string, FieldInfo> found in physical)
                if (!spec.Physical.ContainsKey(found.Key))
                    diagnostics.Add(Diagnostic(payloadId, found.Key, "record contains an unclassified physical field"));

            foreach (KeyValuePair<string, FieldSpec> field in spec.Fields)
                if (spec.Properties.TryGetValue(field.Key, out string propertyType) && field.Value.Type != propertyType)
                    diagnostics.Add(Diagnostic(payloadId, field.Key,
                        "logical field mapping type differs from its independent property schema"));
            ValidateConstructors(payloadId, recordType, diagnostics);
            return diagnostics.ToArray();
        }

        private static void ValidateSources(string payload, RecordSpec spec, Func<string, string> read,
            List<StateFieldDiagnostic> diagnostics)
        {
            foreach (KeyValuePair<string, FieldSpec> item in spec.Fields)
            {
                CheckSource(payload, item.Key, item.Value.CaptureFile, item.Value.Capture, "capture", read, diagnostics);
                CheckSource(payload, item.Key, item.Value.CodecFile, item.Value.Codec, "codec", read, diagnostics);
                CheckSource(payload, item.Key, item.Value.InstallFile, item.Value.Install, "install", read, diagnostics);
            }
        }

        private static void CheckSource(string payload, string field, string file, string token, string role,
            Func<string, string> read, List<StateFieldDiagnostic> diagnostics)
        {
            if (string.IsNullOrEmpty(token)) return;
            string source = read(file);
            if (source == null || !source.Contains(token))
                diagnostics.Add(Diagnostic(payload, field, "the exact " + role + " token is absent from " + file));
        }

        private static bool ValidateRuntimeRecordSet()
        {
            if (SnapshotType == null || PointType == null || WorldZoneRecordType == null ||
                ValidateRecordType(StateFieldManifest.ZoneNavSnapshotPayloadId, SnapshotType).Length != 0 ||
                ValidateRecordType(StateFieldManifest.ZoneNavPointPayloadId, PointType).Length != 0 ||
                ValidateRecordType(StateFieldManifest.ZoneNavWorldZonePayloadId, WorldZoneRecordType).Length != 0)
                return false;
            return true;
        }

        private static void ValidateConstructors(string payloadId, Type recordType, List<StateFieldDiagnostic> diagnostics)
        {
            ConstructorInfo[] constructors = recordType.GetConstructors(InstanceDeclared);
            if (payloadId == StateFieldManifest.ZoneNavSnapshotPayloadId)
            {
                Type point = recordType.Assembly.GetType(EntryType, false);
                Type worldZone = recordType.Assembly.GetType(WorldZoneType, false);
                if (point == null || worldZone == null)
                { diagnostics.Add(Diagnostic(payloadId, recordType.Name, "exact nested record types are missing from the record assembly")); return; }
                Type pointList = typeof(IList<>).MakeGenericType(point);
                Type zoneList = typeof(IList<>).MakeGenericType(worldZone);
                ConstructorInfo six = recordType.GetConstructor(InstanceDeclared, null,
                    new[] { typeof(uint), typeof(IList<string>), typeof(ulong), pointList, typeof(bool), typeof(int) }, null);
                ConstructorInfo seven = recordType.GetConstructor(InstanceDeclared, null,
                    new[] { typeof(uint), typeof(IList<string>), typeof(ulong), pointList, typeof(bool), typeof(int), zoneList }, null);
                if (constructors.Length != 2 || six == null || seven == null || !six.IsAssembly || !seven.IsAssembly)
                    diagnostics.Add(Diagnostic(payloadId, recordType.Name, "root constructors must be exactly the two pinned internal six/seven-argument overloads"));
            }
            else if (payloadId == StateFieldManifest.ZoneNavPointPayloadId)
            {
                ConstructorInfo ctor = recordType.GetConstructor(InstanceDeclared, null, new[] { typeof(string), typeof(bool) }, null);
                if (constructors.Length != 1 || ctor == null || !ctor.IsPublic)
                    diagnostics.Add(Diagnostic(payloadId, recordType.Name, "point record must expose exactly its pinned public constructor"));
            }
            else
            {
                ConstructorInfo ctor = recordType.GetConstructor(InstanceDeclared, null,
                    new[] { typeof(string), typeof(ulong), typeof(IList<bool>), typeof(IList<bool>), typeof(IList<long>) }, null);
                if (constructors.Length != 1 || ctor == null || !ctor.IsPublic)
                    diagnostics.Add(Diagnostic(payloadId, recordType.Name, "WorldZone record must expose exactly its pinned public constructor"));
            }
        }

        private static RecordSpec SpecFor(string payload) =>
            payload == StateFieldManifest.ZoneNavSnapshotPayloadId ? SnapshotSpec :
            payload == StateFieldManifest.ZoneNavPointPayloadId ? PointSpec :
            payload == StateFieldManifest.ZoneNavWorldZonePayloadId ? WorldZoneSpec : null;

        private static RecordSpec BuildSnapshotSpec()
        {
            string[] names = { "Sequence", "KnownZones", "LayoutHash", "Points", "TeleportLocked", "TeleportLockParam", "WorldZones" };
            var properties = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Sequence"] = "System.UInt32", ["KnownZones"] = "System.Collections.Generic.IList`1[System.String]",
                ["LayoutHash"] = "System.UInt64", ["Points"] = "System.Collections.Generic.IList`1[" + EntryType + "]",
                ["TeleportLocked"] = "System.Boolean", ["TeleportLockParam"] = "System.Int32",
                ["WorldZones"] = "System.Collections.Generic.IList`1[" + WorldZoneType + "]"
            };
            var physical = PhysicalFromProperties(properties);
            var fields = new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["Sequence"] = new FieldSpec(properties["Sequence"], StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming,
                    "Sequence = sequence;", CodecFile, "writer.Write(snapshot.Sequence);", CodecFile, "", ""),
                ["KnownZones"] = new FieldSpec(properties["KnownZones"], StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "zones = Zones.ToArray();", StateFile, "foreach (string zone in snapshot.KnownZones) writer.Write(zone);", CodecFile,
                    "native.Zones.AddRange(preparedZones);", ProjectionFile, StateFieldManifest.CampaignSavePayloadId, "known_world_zones"),
                ["LayoutHash"] = new FieldSpec(properties["LayoutHash"], StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming,
                    "LayoutHash = layoutHash;", CodecFile, "writer.Write(snapshot.LayoutHash);", CodecFile, "", ""),
                ["Points"] = new FieldSpec(properties["Points"], StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign, StateFieldDisposition.RecurseIntoChildren,
                    "Points = new List<ZoneNavPointSnapshot>(points).AsReadOnly();", CodecFile, "writer.Write((ushort)snapshot.Points.Count);", CodecFile, "", ""),
                ["TeleportLocked"] = new FieldSpec(properties["TeleportLocked"], StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedNavigationSession, StateFieldDisposition.InstallAdmittedNavigationSession,
                    "TeleportLocked = teleportLocked;", CodecFile, "writer.Write(snapshot.TeleportLocked);", CodecFile,
                    "playerData.SetParam(\"lock_tp\", incoming.TeleportLocked ? 1f : 0f);", SyncFile),
                ["TeleportLockParam"] = new FieldSpec(properties["TeleportLockParam"], StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedNavigationSession, StateFieldDisposition.InstallAdmittedNavigationSession,
                    "TeleportLockParam = teleportLockParam;", CodecFile, "writer.Write(snapshot.TeleportLockParam);", CodecFile,
                    "playerData.SetParam(\"lock_tp_param\", (float)incoming.TeleportLockParam);", SyncFile),
                ["WorldZones"] = new FieldSpec(properties["WorldZones"], StateOwnershipKind.ContextualSplit, StateFieldLane.AdmittedNavigationProjection, StateFieldDisposition.RecurseIntoChildren,
                    "WorldZones = worldZones == null ? null : new List<ZoneNavWorldZoneSnapshot>(worldZones).AsReadOnly();", CodecFile,
                    "writer.Write((ushort)snapshot.WorldZones.Count);", CodecFile, "", "")
            };
            return new RecordSpec("ZoneNavSnapshot", fields, properties, physical, names);
        }

        private static RecordSpec BuildPointSpec()
        {
            string[] names = { "Tag", "Enabled" };
            var properties = new Dictionary<string, string>(StringComparer.Ordinal)
            { ["Tag"] = "System.String", ["Enabled"] = "System.Boolean" };
            var physical = PhysicalFromProperties(properties);
            var fields = new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["Tag"] = new FieldSpec("System.String", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming,
                    "Tag = tag;", CodecFile, "fallbackWriter.Write(point.Tag);", CodecFile, "", ""),
                ["Enabled"] = new FieldSpec("System.Boolean", StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "Enabled = enabled;", CodecFile, "fallbackWriter.Write(point.Enabled);", CodecFile,
                    "target.GameObject.SetActive(target.Enabled);", SyncFile, StateFieldManifest.SavedGDPointPayloadId, "enabled")
            };
            return new RecordSpec("ZoneNavPointSnapshot", fields, properties, physical, names);
        }

        private static RecordSpec BuildWorldZoneSpec()
        {
            string[] names = { "Id", "LayoutHash", "CachedColliders", "RootColliders", "Members" };
            var properties = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Id"] = "System.String", ["LayoutHash"] = "System.UInt64",
                ["CachedColliders"] = "System.Collections.Generic.IList`1[System.Boolean]",
                ["RootColliders"] = "System.Collections.Generic.IList`1[System.Boolean]",
                ["Members"] = "System.Collections.Generic.IList`1[System.Int64]"
            };
            var physical = PhysicalFromProperties(properties);
            var fields = new Dictionary<string, FieldSpec>(StringComparer.Ordinal)
            {
                ["Id"] = new FieldSpec("System.String", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming,
                    "Id = id;", CodecFile, "writer.Write(zone.Id);", CodecFile, "", ""),
                ["LayoutHash"] = new FieldSpec("System.UInt64", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope, StateFieldDisposition.ConsumeAsFraming,
                    "LayoutHash = layoutHash;", CodecFile, "writer.Write(zone.LayoutHash);", CodecFile, "", ""),
                ["CachedColliders"] = new FieldSpec(properties["CachedColliders"], StateOwnershipKind.Campaign, StateFieldLane.AdmittedNavigationProjection, StateFieldDisposition.InstallAdmittedNavigationProjection,
                    "CachedColliders = cachedColliders == null ? null : new List<bool>(cachedColliders).AsReadOnly();", CodecFile,
                    "zone.CachedColliders[i]", CodecFile, "target.Collider.enabled = target.Enabled;", SyncFile),
                ["RootColliders"] = new FieldSpec(properties["RootColliders"], StateOwnershipKind.Campaign, StateFieldLane.AdmittedNavigationProjection, StateFieldDisposition.InstallAdmittedNavigationProjection,
                    "RootColliders = rootColliders == null ? null : new List<bool>(rootColliders).AsReadOnly();", CodecFile,
                    "zone.RootColliders[i - zone.CachedColliders.Count]", CodecFile, "target.Collider.enabled = target.Enabled;", SyncFile),
                ["Members"] = new FieldSpec(properties["Members"], StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign, StateFieldDisposition.InstallAuthoritative,
                    "Members = members == null ? null : new List<long>(members).AsReadOnly();", CodecFile,
                    "foreach (long member in zone.Members) writer.Write(member);", CodecFile,
                    "TryInstallWorldZoneMembership(projection.WorldZones, incoming.WorldZones)", SyncFile)
            };
            return new RecordSpec("ZoneNavWorldZoneSnapshot", fields, properties, physical, names);
        }

        private static Dictionary<string, string> PhysicalFromProperties(Dictionary<string, string> properties)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> property in properties)
                result["<" + property.Key + ">k__BackingField"] = property.Value;
            return result;
        }

        private static bool TypeMatches(Type actual, string expected, Type recordType)
        {
            if (expected.StartsWith("System.Collections.Generic.IList`1[", StringComparison.Ordinal))
            {
                if (!actual.IsGenericType || actual.GetGenericTypeDefinition() != typeof(IList<>)) return false;
                string expectedArgument = expected.Substring("System.Collections.Generic.IList`1[".Length);
                expectedArgument = expectedArgument.Substring(0, expectedArgument.Length - 1);
                Type expectedElement = recordType.Assembly.GetType(expectedArgument, false);
                if (expectedArgument == "System.String") expectedElement = typeof(string);
                else if (expectedArgument == "System.Boolean") expectedElement = typeof(bool);
                else if (expectedArgument == "System.Int64") expectedElement = typeof(long);
                return expectedElement != null && ReferenceEquals(actual.GetGenericArguments()[0], expectedElement);
            }
            return TypeSignature(actual) == expected;
        }

        private static string TypeSignature(Type type)
        {
            if (type == null) return string.Empty;
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IList<>))
                return "System.Collections.Generic.IList`1[" + TypeSignature(type.GetGenericArguments()[0]) + "]";
            return type.FullName ?? string.Empty;
        }

        private static StateFieldDiagnostic Diagnostic(string payload, string field, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch, payload, field, message);
    }
}
