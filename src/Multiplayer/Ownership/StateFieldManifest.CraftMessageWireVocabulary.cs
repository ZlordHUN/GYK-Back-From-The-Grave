using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent CLR and source vocabulary for the existing GCRF v1 envelope
    /// and its five CraftEvent body grammars. It certifies field scope only; the
    /// transport and craft adapter still prove actor, session, target and lease.
    /// </summary>
    internal static class CraftMessageWireProtocolVocabulary
    {
        private const BindingFlags DeclaredInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags AllMembers = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic;
        private const string Namespace = "GraveyardKeeperCoop.Multiplayer";
        private const string MessageFile = "Multiplayer/Gameplay/CraftMessageCodec.cs";
        private const string EventFile = "Multiplayer/Gameplay/CraftEventCodec.cs";
        private const string SyncFile = "Multiplayer/Gameplay/CraftSync.cs";
        private const string SessionFile = "Multiplayer/Gameplay/CraftSync.Session.cs";
        private const string SettlementFile = "Multiplayer/Gameplay/CraftSettlementCodec.cs";
        private const string SettlementSinkFile = "Multiplayer/Gameplay/CraftSync.Settlement.cs";
        private const string ContainerDeltaFile = "Multiplayer/Gameplay/CraftContainerDeltaCodec.cs";
        private const string ContainerDeltaSinkFile = "Multiplayer/Gameplay/CraftSync.ContainerDelta.cs";
        private static readonly Assembly RecordAssembly = typeof(CraftMessageWireProtocolVocabulary).Assembly;
        private static readonly Type MessageType = RecordAssembly.GetType(Namespace + ".CraftMessage", false);
        private static readonly Type EventType = RecordAssembly.GetType(Namespace + ".CraftEvent", false);
        private static readonly Type SettlementType = RecordAssembly.GetType(Namespace + ".CraftSettlement", false);
        private static readonly Type ContainerDeltaType = RecordAssembly.GetType(Namespace + ".CraftContainerDelta", false);
        private const string CraftStateEntryTypeName = Namespace + ".CraftSync+CraftStateEntry";

        private sealed class FieldSpec
        {
            internal FieldSpec(Type type, StateOwnershipKind owner, StateFieldLane lane,
                StateFieldDisposition disposition, bool serialized, string condition,
                string capture, string codec, string effect, string captureFile,
                string codecFile, string effectFile)
                : this(type?.FullName, owner, lane, disposition, serialized, condition,
                    capture, codec, effect, captureFile, codecFile, effectFile)
            {
            }

            internal FieldSpec(string typeName, StateOwnershipKind owner, StateFieldLane lane,
                StateFieldDisposition disposition, bool serialized, string condition,
                string capture, string codec, string effect, string captureFile,
                string codecFile, string effectFile)
            {
                TypeName = typeName;
                Owner = owner;
                Lane = lane;
                Disposition = disposition;
                Serialized = serialized;
                Condition = condition;
                Capture = capture;
                Codec = codec;
                Effect = effect;
                CaptureFile = captureFile;
                CodecFile = codecFile;
                EffectFile = effectFile;
            }

            internal string TypeName { get; }
            internal StateOwnershipKind Owner { get; }
            internal StateFieldLane Lane { get; }
            internal StateFieldDisposition Disposition { get; }
            internal bool Serialized { get; }
            internal string Condition { get; }
            internal string Capture { get; }
            internal string Codec { get; }
            internal string Effect { get; }
            internal string CaptureFile { get; }
            internal string CodecFile { get; }
            internal string EffectFile { get; }
        }

        private sealed class SourceClaim
        {
            internal SourceClaim(string payload, string field, string file, string token)
            {
                Payload = payload;
                Field = field;
                File = file;
                Token = token;
            }
            internal string Payload { get; }
            internal string Field { get; }
            internal string File { get; }
            internal string Token { get; }
        }

        private static readonly Dictionary<string, FieldSpec> MessageFields = BuildMessageFields();
        private static readonly Dictionary<string, FieldSpec> EventFields = BuildEventFields();
        private static readonly Dictionary<string, string> MessagePhysical = BuildMessagePhysical();
        private static readonly Dictionary<string, string> EventPhysical = BuildEventPhysical();
        private static readonly Dictionary<string, FieldSpec> SettlementFields = BuildSettlementFields();
        private static readonly Dictionary<string, string> SettlementPhysical = BuildSettlementPhysical();
        private static readonly Dictionary<string, FieldSpec> ContainerDeltaFields = BuildContainerDeltaFields();
        private static readonly Dictionary<string, string> ContainerDeltaPhysical = BuildContainerDeltaPhysical();
        private static readonly SourceClaim[] VariantEvidence = BuildVariantEvidence();
        private static readonly bool MessageTypeMatches = ValidateRecordType(
            StateFieldManifest.CraftMessagePayloadId, MessageType).Length == 0;
        private static readonly bool EventTypeMatches = ValidateRecordType(
            StateFieldManifest.CraftEventPayloadId, EventType).Length == 0;
        private static readonly bool SettlementTypeMatches = ValidateRecordType(
            StateFieldManifest.CraftSettlementPayloadId, SettlementType).Length == 0;
        private static readonly bool ContainerDeltaTypeMatches = ValidateRecordType(
            StateFieldManifest.CraftContainerDeltaPayloadId, ContainerDeltaType).Length == 0;

        internal static bool IsPayload(string payloadId) =>
            IsMessagePayload(payloadId) || IsEventPayload(payloadId) || IsSettlementPayload(payloadId) ||
            IsContainerDeltaPayload(payloadId);

        internal static bool IsExactLogicalField(string payloadId, string fieldName) =>
            FieldsFor(payloadId)?.ContainsKey(fieldName ?? string.Empty) == true;

        internal static bool EnsureMessageCoverage() => MessageTypeMatches &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.CraftMessagePayloadId, MessageType);

        internal static bool EnsureEventCoverage() => EventTypeMatches &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.CraftEventPayloadId, EventType);

        internal static bool EnsureSettlementCoverage() => SettlementTypeMatches &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.CraftSettlementPayloadId, SettlementType);

        internal static bool EnsureContainerDeltaCoverage() => ContainerDeltaTypeMatches &&
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.CraftContainerDeltaPayloadId, ContainerDeltaType);

        internal static bool EnsureAllCoverage() => EnsureMessageCoverage() && EnsureEventCoverage() &&
            EnsureSettlementCoverage() && EnsureContainerDeltaCoverage();

        internal static string[] GetExpectedPhysicalFields(string payloadId)
        {
            Dictionary<string, string> expected = PhysicalFieldsFor(payloadId);
            if (expected == null) return Array.Empty<string>();
            var names = new List<string>(expected.Keys);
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
                            "GCRF field is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }
            }

            foreach (KeyValuePair<string, FieldSpec> pair in expected)
            {
                if (!actual.TryGetValue(pair.Key, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, pair.Key, "the pinned GCRF record requires this exact field"));
                    continue;
                }

                FieldSpec spec = pair.Value;
                if (rule.Ownership != spec.Owner || rule.Lane != spec.Lane ||
                    rule.Disposition != spec.Disposition || rule.Serialized != spec.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.CraftMessageWireField ||
                    !string.Equals(rule.AnchorName, pair.Key, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureToken, spec.Capture, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecToken, spec.Codec, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallToken, spec.Effect, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureFile, spec.CaptureFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecFile, spec.CodecFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallFile, spec.EffectFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.SerializationCondition, spec.Condition, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payloadId, pair.Key,
                        "owner, framing/operation lane, exact source roles or five-way grammar condition differs from the pinned GCRF vocabulary"));
                string expectedType = LogicalTypeName(payloadId, pair.Key);
                if (expectedType == null || !string.Equals(spec.TypeName, expectedType, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payloadId, pair.Key,
                        "logical field type no longer maps to its exact CLR record member"));
                actual.Remove(pair.Key);
            }

            foreach (KeyValuePair<string, StateFieldRule> unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key,
                    "field is outside the exact GCRF v1 vocabulary"));
            return diagnostics.ToArray();
        }

        /// <summary>Audits every inline event writer, body reader and effect sink independently.</summary>
        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> readSource)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            if (readSource == null)
            {
                diagnostics.Add(Diagnostic(StateFieldManifest.CraftEventPayloadId, string.Empty,
                    "no source reader was supplied for GCRF variant evidence"));
                return diagnostics.ToArray();
            }
            var cache = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < VariantEvidence.Length; i++)
            {
                SourceClaim claim = VariantEvidence[i];
                if (!cache.TryGetValue(claim.File, out string source))
                {
                    source = readSource(claim.File);
                    cache.Add(claim.File, source);
                }
                if (string.IsNullOrEmpty(source))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceFileMissing,
                        claim.Payload, claim.Field, "variant evidence source is unavailable: " + claim.File));
                else if (source.IndexOf(claim.Token, StringComparison.Ordinal) < 0)
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.SourceTokenMissing,
                        claim.Payload, claim.Field, "pinned event writer, grammar reader or consumer site is missing: " + claim.Token));
            }
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(string payloadId, Type recordType)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            Dictionary<string, FieldSpec> logical = FieldsFor(payloadId);
            Dictionary<string, string> physicalExpected = PhysicalFieldsFor(payloadId);
            if (logical == null || physicalExpected == null) return diagnostics.ToArray();
            if (recordType == null)
            {
                diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MissingMemberType,
                    payloadId, string.Empty, "the exact GCRF record type is unavailable"));
                return diagnostics.ToArray();
            }

            string expectedName = IsMessagePayload(payloadId) ? "CraftMessage"
                : IsSettlementPayload(payloadId) ? "CraftSettlement"
                : IsContainerDeltaPayload(payloadId) ? "CraftContainerDelta" : "CraftEvent";
            if (recordType.Name != expectedName || recordType.Namespace != Namespace ||
                !recordType.IsNotPublic || !recordType.IsClass || !recordType.IsSealed ||
                recordType.BaseType != typeof(object) || recordType.IsNested)
                diagnostics.Add(Diagnostic(payloadId, recordType.Name,
                    "record must be the exact internal sealed top-level class directly based on object"));

            var physical = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type current = recordType; current != null && current != typeof(object); current = current.BaseType)
                foreach (FieldInfo field in current.GetFields(AllMembers | BindingFlags.DeclaredOnly))
                    if (!physical.ContainsKey(field.Name)) physical.Add(field.Name, field);
                    else diagnostics.Add(Diagnostic(payloadId, field.Name, "record has duplicate or inherited physical fields"));

            foreach (KeyValuePair<string, string> expected in physicalExpected)
            {
                if (!physical.TryGetValue(expected.Key, out FieldInfo field))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, expected.Key, "the pinned physical GCRF field is missing"));
                    continue;
                }
                if (!string.Equals(field.FieldType.FullName, expected.Value, StringComparison.Ordinal) ||
                    field.IsStatic || !field.IsPrivate || !field.IsInitOnly)
                    diagnostics.Add(Diagnostic(payloadId, expected.Key,
                        "physical field type or readonly instance shape changed"));
                physical.Remove(expected.Key);
            }
            foreach (KeyValuePair<string, FieldInfo> unexpected in physical)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key, "record contains an unclassified physical field"));

            var expectedProperties = IsMessagePayload(payloadId) ? MessageProperties()
                : IsSettlementPayload(payloadId) ? SettlementProperties()
                : IsContainerDeltaPayload(payloadId) ? ContainerDeltaProperties() : EventProperties();
            var properties = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
            foreach (PropertyInfo property in recordType.GetProperties(AllMembers | BindingFlags.DeclaredOnly))
                if (!properties.ContainsKey(property.Name)) properties.Add(property.Name, property);
                else diagnostics.Add(Diagnostic(payloadId, property.Name, "record exposes a duplicate property"));
            foreach (KeyValuePair<string, string> expected in expectedProperties)
            {
                if (!properties.TryGetValue(expected.Key, out PropertyInfo property))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payloadId, expected.Key, "the pinned public logical property is missing"));
                    continue;
                }
                if (!string.Equals(property.PropertyType.FullName, expected.Value, StringComparison.Ordinal) ||
                    property.GetIndexParameters().Length != 0 ||
                    property.GetMethod == null || !property.GetMethod.IsPublic || property.GetMethod.IsStatic ||
                    property.SetMethod != null)
                    diagnostics.Add(Diagnostic(payloadId, expected.Key,
                        "logical property type or public getter-only shape changed"));
                properties.Remove(expected.Key);
            }
            foreach (KeyValuePair<string, PropertyInfo> unexpected in properties)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key, "record has an unclassified logical property"));

            ValidateConstructor(payloadId, recordType, diagnostics);
            return diagnostics.ToArray();
        }

        private static void ValidateConstructor(string payloadId, Type recordType,
            List<StateFieldDiagnostic> diagnostics)
        {
            if (IsContainerDeltaPayload(payloadId))
            {
                ValidateContainerDeltaConstructor(payloadId, recordType, diagnostics);
                return;
            }
            string[] signature = IsMessagePayload(payloadId)
                ? new[] { "System.UInt64", "System.UInt64", "System.UInt64", "System.UInt64", "System.UInt32", "System.Byte", "System.Byte[]" }
                : IsSettlementPayload(payloadId)
                    ? new[] { "System.UInt32", "System.Byte", "System.UInt32", "System.UInt32", "System.UInt64", "System.UInt64", "System.Int64", "System.String", "System.String", "System.Single", "System.Single", "System.Single", "System.String", "System.Int32", "System.UInt32", "System.Byte", "System.Byte", "System.Byte", "System.Byte", "System.UInt64", "System.String", "System.Guid", "System.Byte", "System.Int32", "System.Byte[][]", "System.UInt64" }
                    : new[] { "System.UInt32", "System.Byte", "System.UInt32", "System.UInt64", "System.UInt32", "System.Boolean", "System.String", "System.String", "System.Boolean", "System.Int64", "System.String", "System.String", "System.Single", "System.Single", "System.Single", CraftStateEntryTypeName, "System.Byte", "System.UInt32", "System.Byte", "System.UInt16", "System.UInt64", "System.Byte[][]", "System.UInt16" };
            ConstructorInfo[] constructors = recordType.GetConstructors(BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            bool exact = constructors.Length == 1 && constructors[0].IsAssembly;
            if (exact)
            {
                ParameterInfo[] parameters = constructors[0].GetParameters();
                exact = parameters.Length == signature.Length;
                for (int i = 0; exact && i < parameters.Length; i++)
                    exact = string.Equals(parameters[i].ParameterType.FullName, signature[i], StringComparison.Ordinal);
            }
            if (!exact)
                diagnostics.Add(Diagnostic(payloadId, ".ctor", "the exact internal record constructor signature changed"));
        }

        private static Dictionary<string, string> MessageProperties() => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["LobbyId"] = "System.UInt64", ["HostSteamId"] = "System.UInt64", ["Epoch"] = "System.UInt64",
            ["ActorSteamId"] = "System.UInt64", ["Sequence"] = "System.UInt32", ["Subtype"] = "System.Byte"
        };

        private static Dictionary<string, string> ContainerDeltaProperties() => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Sequence"] = "System.UInt32", ["Subtype"] = "System.Byte", ["OperationId"] = "System.UInt64",
            ["Iteration"] = "System.UInt16", ["LeaseRevision"] = "System.UInt32", ["CraftId"] = "System.String",
            ["UniqueId"] = "System.Int64", ["ObjId"] = "System.String", ["CustomTag"] = "System.String",
            ["PosX"] = "System.Single", ["PosY"] = "System.Single", ["PosZ"] = "System.Single",
            ["Kind"] = "System.Byte", ["Entries"] = "GraveyardKeeperCoop.Multiplayer.CraftContainerEntry[]",
            ["TargetSteamId"] = "System.UInt64", ["Outcome"] = "System.Byte", ["Refusal"] = "System.Byte"
        };

        private static Dictionary<string, string> EventProperties() => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Sequence"] = "System.UInt32", ["Subtype"] = "System.Byte", ["RequestId"] = "System.UInt32",
            ["TargetSteamId"] = "System.UInt64", ["LeaseRevision"] = "System.UInt32", ["Granted"] = "System.Boolean",
            ["Reason"] = "System.String", ["CraftId"] = "System.String", ["IsWorkContinuation"] = "System.Boolean",
            ["UniqueId"] = "System.Int64", ["ObjId"] = "System.String", ["CustomTag"] = "System.String",
            ["PosX"] = "System.Single", ["PosY"] = "System.Single", ["PosZ"] = "System.Single",
            ["Intent"] = "System.Byte", ["CheckpointRevision"] = "System.UInt32", ["DurabilityIndex"] = "System.Byte",
            ["ClaimAmount"] = "System.UInt16", ["OperationId"] = "System.UInt64", ["Documents"] = "System.Byte[][]",
            ["Iteration"] = "System.UInt16"
        };

        private static Dictionary<string, string> SettlementProperties() => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Sequence"] = "System.UInt32", ["Subtype"] = "System.Byte", ["RequestId"] = "System.UInt32",
            ["OrderId"] = "System.UInt32", ["TargetSteamId"] = "System.UInt64", ["RequesterSteamId"] = "System.UInt64",
            ["UniqueId"] = "System.Int64", ["ObjId"] = "System.String", ["CustomTag"] = "System.String",
            ["PosX"] = "System.Single", ["PosY"] = "System.Single", ["PosZ"] = "System.Single",
            ["CraftId"] = "System.String", ["Amount"] = "System.Int32", ["LeaseRevision"] = "System.UInt32",
            ["Flags"] = "System.Byte", ["Outcome"] = "System.Byte", ["Credited"] = "System.Byte",
            ["Overflow"] = "System.Byte", ["RefundOpId"] = "System.UInt64", ["Reason"] = "System.String",
            ["CustodyId"] = "System.Guid", ["DurabilityIndex"] = "System.Byte", ["DurabilityCredit"] = "System.Int32",
            ["Documents"] = "System.Byte[][]", ["OperationId"] = "System.UInt64"
        };

        private static string LogicalTypeName(string payloadId, string fieldName)
        {
            if (IsMessagePayload(payloadId))
            {
                if (fieldName == "payload") return "System.Byte[]";
                Dictionary<string, string> properties = MessageProperties();
                return properties.TryGetValue(fieldName, out string type) ? type : null;
            }
            if (IsSettlementPayload(payloadId))
                return SettlementProperties().TryGetValue(fieldName, out string settlementType) ? settlementType : null;
            if (IsContainerDeltaPayload(payloadId))
                return ContainerDeltaProperties().TryGetValue(fieldName, out string deltaType) ? deltaType : null;
            if (fieldName == "finalState") return CraftStateEntryTypeName;
            Dictionary<string, string> eventProperties = EventProperties();
            return eventProperties.TryGetValue(fieldName, out string eventType) ? eventType : null;
        }

        private static Dictionary<string, FieldSpec> BuildMessageFields()
        {
            var fields = new Dictionary<string, FieldSpec>(StringComparer.Ordinal);
            fields.Add("LobbyId", Message(typeof(ulong), "LobbyId = lobbyId;", "writer.Write(lobbyId);"));
            fields.Add("HostSteamId", Message(typeof(ulong), "HostSteamId = hostId;", "writer.Write(hostId);"));
            fields.Add("Epoch", Message(typeof(ulong), "Epoch = epoch;", "writer.Write(epoch);"));
            fields.Add("ActorSteamId", Message(typeof(ulong), "ActorSteamId = actorId;", "writer.Write(actorId);"));
            fields.Add("Sequence", new FieldSpec(typeof(uint), StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                StateFieldDisposition.RecomputeLocally, false, string.Empty, "Sequence = sequence;", string.Empty,
                string.Empty, MessageFile, string.Empty, string.Empty));
            fields.Add("Subtype", new FieldSpec(typeof(byte), StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                StateFieldDisposition.RecomputeLocally, false, string.Empty, "Subtype = subtype;", string.Empty,
                string.Empty, MessageFile, string.Empty, string.Empty));
            fields.Add("payload", new FieldSpec(typeof(byte[]), StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                StateFieldDisposition.ConsumeAsFraming, true, "Always", "payload = (byte[])body.Clone();",
                "writer.Write(frozen);", string.Empty, MessageFile, MessageFile, string.Empty));
            return fields;
        }

        private static Dictionary<string, FieldSpec> BuildEventFields()
        {
            var fields = new Dictionary<string, FieldSpec>(StringComparer.Ordinal);
            fields.Add("Sequence", Framing(typeof(uint), "Sequence = sequence;", "uint sequence = reader.ReadUInt32();"));
            fields.Add("Subtype", Framing(typeof(byte), "Subtype = subtype;", "byte subtype = reader.ReadByte();"));
            fields.Add("RequestId", Operation(typeof(uint), "Subtype == 4 || Subtype == 5", "RequestId = requestId;",
                "request = reader.ReadUInt32();", "pending.RequestId != requestId"));
            fields.Add("TargetSteamId", Operation(typeof(ulong), "Subtype == 5", "TargetSteamId = targetSteamId;",
                "target = reader.ReadUInt64();", "RefuseLegacyLeaseFrame(senderID, \"decision\");"));
            fields.Add("LeaseRevision", Operation(typeof(uint), "Subtype == 1 || Subtype == 5", "LeaseRevision = leaseRevision;",
                "revision = reader.ReadUInt32();", "CraftCompletionAuthority.TryCapture(context, target, uniqueId, senderID.m_SteamID,"));
            fields.Add("Granted", Operation(typeof(bool), "Subtype == 5", "Granted = granted;",
                "granted = CraftSnapshotCodec.ReadBool(reader);", "if (granted && (revision == 0U || revision == uint.MaxValue)) return;"));
            fields.Add("Reason", Operation(typeof(string), "Subtype == 5", "Reason = reason;",
                "reason = CraftSnapshotCodec.ReadString(reader);", "reason == CraftIdentityExhaustedReason"));
            fields.Add("CraftId", Operation(typeof(string), "Subtype >= 1 && Subtype <= 4", "CraftId = craftId;",
                "craftId = CraftSnapshotCodec.ReadString(reader);", "balance?.GetDataOrNull<CraftDefinition>(craftId)"));
            fields.Add("IsWorkContinuation", Operation(typeof(bool), "Subtype == 2", "IsWorkContinuation = continuation;",
                "continuation = CraftSnapshotCodec.ReadBool(reader);", "continuation={isWorkContinuation}"));
            fields.Add("Intent", Operation(typeof(byte), "Subtype == 4", "Intent = intent;",
                "intent = reader.ReadByte();", "intent == LeaseIntentCancel"));
            fields.Add("CheckpointRevision", Operation(typeof(uint), "Subtype == 2", "CheckpointRevision = checkpointRevision;",
                "if (subtype == 2 && !ReadClaimTail(reader, continuation, out checkpointRevision, out durabilityIndex, out claimAmount, out operationId, out documents)) return false;", "EvaluatePayerClaim(senderID.m_SteamID, claimedCraft, craft,"));
            fields.Add("DurabilityIndex", Operation(typeof(byte), "Subtype == 2", "DurabilityIndex = durabilityIndex;",
                "if (subtype == 2 && !ReadClaimTail(reader, continuation, out checkpointRevision, out durabilityIndex, out claimAmount, out operationId, out documents)) return false;", "EvaluatePayerClaim(senderID.m_SteamID, claimedCraft, craft,"));
            fields.Add("Documents", Operation(typeof(byte[][]), "Subtype == 2", "Documents = CraftEventCodec.CopyDocuments(documents);",
                "if (subtype == 2 && !ReadClaimTail(reader, continuation, out checkpointRevision, out durabilityIndex, out claimAmount, out operationId, out documents)) return false;", "EvaluatePayerClaim(senderID.m_SteamID, claimedCraft, craft,"));
            fields.Add("ClaimAmount", Operation(typeof(ushort), "Subtype == 2", "ClaimAmount = claimAmount;",
                "if (subtype == 2 && !ReadClaimTail(reader, continuation, out checkpointRevision, out durabilityIndex, out claimAmount, out operationId, out documents)) return false;", "EvaluatePayerClaim(senderID.m_SteamID, claimedCraft, craft,"));
            fields.Add("Iteration", Operation(typeof(ushort), "Subtype == 1", "Iteration = iteration;",
                "iteration = reader.ReadUInt16();", "replay.Contains(completionKey)"));
            fields.Add("OperationId", Operation(typeof(ulong), "Subtype == 1 || Subtype == 2", "OperationId = operationId;",
                "if (subtype == 2 && !ReadClaimTail(reader, continuation, out checkpointRevision, out durabilityIndex, out claimAmount, out operationId, out documents)) return false;", "startOperations.Examine(senderID.m_SteamID, claimOperationId, canonicalId, craftId)"));
            fields.Add("UniqueId", Operation(typeof(long), "Always", "UniqueId = uniqueId;",
                "uniqueId = reader.ReadInt64();", "remoteCraftAuthority[canonicalId] = senderID.m_SteamID;"));
            fields.Add("ObjId", Operation(typeof(string), "Subtype >= 1 && Subtype <= 4", "ObjId = objId;",
                "objId = CraftSnapshotCodec.ReadString(reader);", "ObjId = objId,"));
            fields.Add("CustomTag", Operation(typeof(string), "Subtype >= 1 && Subtype <= 4", "CustomTag = customTag;",
                "tag = CraftSnapshotCodec.ReadString(reader);", "CustomTag = customTag,"));
            fields.Add("PosX", Operation(typeof(float), "Subtype >= 1 && Subtype <= 4", "PosX = x;",
                "x = CraftSnapshotCodec.ReadFloat(reader);", "PosX = position.x,"));
            fields.Add("PosY", Operation(typeof(float), "Subtype >= 1 && Subtype <= 4", "PosY = y;",
                "y = CraftSnapshotCodec.ReadFloat(reader);", "PosY = position.y,"));
            fields.Add("PosZ", Operation(typeof(float), "Subtype >= 1 && Subtype <= 4", "PosZ = z;",
                "z = CraftSnapshotCodec.ReadFloat(reader);", "PosZ = position.z"));
            fields.Add("finalState", new FieldSpec(CraftStateEntryTypeName, StateOwnershipKind.ContextualSplit,
                StateFieldLane.AdmittedWorkstationProjection, StateFieldDisposition.RecurseIntoChildren, true,
                "Subtype == 1 && finalStatePresent", "this.finalState = finalState == null ? null : CraftSnapshot.CloneEntry(finalState);",
                "if (CraftSnapshotCodec.ReadBool(reader)) final = CraftSnapshotCodec.ReadEntry(reader);",
                string.Empty, EventFile, EventFile, string.Empty));
            return fields;
        }

        private static FieldSpec Message(Type type, string capture, string codec) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                StateFieldDisposition.ConsumeAsFraming, true, "Always", capture, codec,
                string.Empty, MessageFile, MessageFile, string.Empty);

        private static FieldSpec Framing(Type type, string capture, string codec) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                StateFieldDisposition.ConsumeAsFraming, true, "Always", capture, codec,
                string.Empty, EventFile, EventFile, string.Empty);

        private static FieldSpec Operation(Type type, string condition, string capture, string codec, string effect) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedCraftOperation,
                StateFieldDisposition.ConsumeAsAdmittedOperation, true, condition, capture, codec,
                effect, EventFile, EventFile, SyncFile);

        private static Dictionary<string, string> BuildMessagePhysical() => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["<LobbyId>k__BackingField"] = "System.UInt64", ["<HostSteamId>k__BackingField"] = "System.UInt64",
            ["<Epoch>k__BackingField"] = "System.UInt64", ["<ActorSteamId>k__BackingField"] = "System.UInt64",
            ["<Sequence>k__BackingField"] = "System.UInt32", ["<Subtype>k__BackingField"] = "System.Byte",
            ["payload"] = "System.Byte[]"
        };

        private static Dictionary<string, string> BuildEventPhysical() => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["<Sequence>k__BackingField"] = "System.UInt32", ["<Subtype>k__BackingField"] = "System.Byte",
            ["<RequestId>k__BackingField"] = "System.UInt32", ["<TargetSteamId>k__BackingField"] = "System.UInt64",
            ["<LeaseRevision>k__BackingField"] = "System.UInt32", ["<Granted>k__BackingField"] = "System.Boolean",
            ["<Reason>k__BackingField"] = "System.String", ["<CraftId>k__BackingField"] = "System.String",
            ["<IsWorkContinuation>k__BackingField"] = "System.Boolean", ["<UniqueId>k__BackingField"] = "System.Int64",
            ["<ObjId>k__BackingField"] = "System.String", ["<CustomTag>k__BackingField"] = "System.String",
            ["<PosX>k__BackingField"] = "System.Single", ["<PosY>k__BackingField"] = "System.Single",
            ["<PosZ>k__BackingField"] = "System.Single", ["finalState"] = CraftStateEntryTypeName,
            ["<Intent>k__BackingField"] = "System.Byte",
            ["<CheckpointRevision>k__BackingField"] = "System.UInt32", ["<DurabilityIndex>k__BackingField"] = "System.Byte",
            ["<ClaimAmount>k__BackingField"] = "System.UInt16", ["<OperationId>k__BackingField"] = "System.UInt64",
            ["<Iteration>k__BackingField"] = "System.UInt16", ["<Documents>k__BackingField"] = "System.Byte[][]"
        };

        private static Dictionary<string, FieldSpec> BuildSettlementFields()
        {
            var fields = new Dictionary<string, FieldSpec>(StringComparer.Ordinal);
            fields.Add("Sequence", SettlementFraming(typeof(uint), "Sequence = sequence;", "uint sequence = reader.ReadUInt32();"));
            fields.Add("Subtype", SettlementFraming(typeof(byte), "Subtype = subtype;", "byte subtype = reader.ReadByte();"));
            fields.Add("RequestId", SettlementOperation(typeof(uint), "Subtype == 6 || Subtype == 9", "RequestId = requestId;",
                "request = reader.ReadUInt32();", "pending.RequestId != requestId"));
            fields.Add("OrderId", SettlementOperation(typeof(uint), "Subtype == 7 || Subtype == 8 || Subtype == 10", "OrderId = orderId;",
                "order = reader.ReadUInt32();", "settlement.OrderId != orderId"));
            fields.Add("TargetSteamId", SettlementOperation(typeof(ulong), "Subtype == 7 || Subtype == 9 || Subtype == 10 || Subtype == 11", "TargetSteamId = targetSteamId;",
                "target = reader.ReadUInt64();", "targetSteamId != context.Session.LocalActorSteamId"));
            fields.Add("RequesterSteamId", SettlementOperation(typeof(ulong), "Subtype == 7 || Subtype == 10", "RequesterSteamId = requesterSteamId;",
                "requester = reader.ReadUInt64();", "Requester = requester,"));
            fields.Add("UniqueId", SettlementOperation(typeof(long), "Always", "UniqueId = uniqueId;",
                "uniqueId = reader.ReadInt64();", "settlements.TryGetValue(uniqueId, out Settlement settlement)"));
            fields.Add("ObjId", SettlementOperation(typeof(string), "Subtype == 6 || Subtype == 7 || Subtype == 10", "ObjId = objId;",
                "objId = ReadString(reader, MaxStationStringBytes);", "ObjId = objId,"));
            fields.Add("CustomTag", SettlementOperation(typeof(string), "Subtype == 6 || Subtype == 7 || Subtype == 10", "CustomTag = customTag;",
                "tag = ReadString(reader, MaxStationStringBytes);", "CustomTag = customTag,"));
            fields.Add("PosX", SettlementOperation(typeof(float), "Subtype == 6 || Subtype == 7 || Subtype == 10", "PosX = x;",
                "x = CraftSnapshotCodec.ReadFloat(reader);", "PosX = position.x,"));
            fields.Add("PosY", SettlementOperation(typeof(float), "Subtype == 6 || Subtype == 7 || Subtype == 10", "PosY = y;",
                "y = CraftSnapshotCodec.ReadFloat(reader);", "PosY = position.y,"));
            fields.Add("PosZ", SettlementOperation(typeof(float), "Subtype == 6 || Subtype == 7 || Subtype == 10", "PosZ = z;",
                "z = CraftSnapshotCodec.ReadFloat(reader);", "PosZ = position.z"));
            fields.Add("CraftId", SettlementOperation(typeof(string), "Subtype == 6 || Subtype == 7 || Subtype == 10", "CraftId = craftId;",
                "craftId = ReadString(reader, MaxRecipeBytes);", "IsCraftingRecipe(craft, recipeId)"));
            fields.Add("Amount", SettlementOperation(typeof(int), "Subtype == 6 || Subtype == 7 || Subtype == 10", "Amount = amount;",
                "amount = reader.ReadInt32();", "craft.craft_amount != amount"));
            fields.Add("LeaseRevision", SettlementOperation(typeof(uint), "Subtype == 7 || Subtype == 8 || Subtype == 9 || Subtype == 10",
                "LeaseRevision = leaseRevision;", "revision = reader.ReadUInt32();",
                "settlement.Job.StartLeaseRevision != leaseRevision"));
            fields.Add("Flags", SettlementOperation(typeof(byte), "Subtype == 6 || Subtype == 7 || Subtype == 10", "Flags = flags;",
                "flags = reader.ReadByte();", "Flags = flags,"));
            fields.Add("Outcome", SettlementOperation(typeof(byte), "Subtype == 8 || Subtype == 9", "Outcome = outcome;",
                "outcome = reader.ReadByte();", "outcome == CraftSettlementCodec.VerdictProceed && (revision == 0U"));
            fields.Add("Credited", SettlementOperation(typeof(byte), "Subtype == 8", "Credited = credited;",
                "credited = reader.ReadByte();", "ApplySettleResult(context, settlement, outcome, credited, overflow, refundOpId);"));
            fields.Add("Overflow", SettlementOperation(typeof(byte), "Subtype == 8", "Overflow = overflow;",
                "overflow = reader.ReadByte();", "ApplySettleResult(context, settlement, outcome, credited, overflow, refundOpId);"));
            fields.Add("RefundOpId", SettlementOperation(typeof(ulong), "Subtype == 8", "RefundOpId = refundOpId;",
                "refundOpId = reader.ReadUInt64();", "ApplySettleResult(context, settlement, outcome, credited, overflow, refundOpId);"));
            fields.Add("Reason", SettlementOperation(typeof(string), "Subtype == 9", "Reason = reason;",
                "reason = ReadString(reader, MaxReasonBytes);", "refused: outcome={outcome} reason={reason}"));
            // Phase B STORY-03 (B5): the order names its job's operation, and the result echoes it.
            fields.Add("OperationId", SettlementOperation(typeof(ulong), "Subtype == 6 || Subtype == 7 || Subtype == 8 || Subtype == 10", "OperationId = operationId;",
                "if (subtype == SubRequest) operationId = reader.ReadUInt64();", "settlement.Job.OperationId != operationId"));
            fields.Add("CustodyId", SettlementOperation(typeof(Guid), "Subtype == 7 || Subtype == 10 || Subtype == 11", "CustodyId = custodyId;",
                "if (orderShaped) custody = ReadOrderCustodyId(reader);", "CraftSettlementCodec.WriteOrderCustodyId(bw, settlement.CustodyId);"));
            fields.Add("DurabilityIndex", SettlementOperation(typeof(byte), "Subtype == 10", "DurabilityIndex = durabilityIndex;",
                "ReadRestoreTail(reader, out durabilityIndex, out durabilityCredit, out documents);",
                "CraftSettlementCodec.TryWriteRestoreTail(bw, record.DurabilityIndex, record.DurabilityCredit, documents);"));
            fields.Add("DurabilityCredit", SettlementOperation(typeof(int), "Subtype == 10", "DurabilityCredit = durabilityCredit;",
                "ReadRestoreTail(reader, out durabilityIndex, out durabilityCredit, out documents);",
                "CraftSettlementCodec.TryWriteRestoreTail(bw, record.DurabilityIndex, record.DurabilityCredit, documents);"));
            fields.Add("Documents", SettlementOperation(typeof(byte[][]), "Subtype == 10", "Documents = documents;",
                "ReadRestoreTail(reader, out durabilityIndex, out durabilityCredit, out documents);",
                "CraftSettlementCodec.TryWriteRestoreTail(bw, record.DurabilityIndex, record.DurabilityCredit, documents);"));
            return fields;
        }

        private static FieldSpec SettlementFraming(Type type, string capture, string codec) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                StateFieldDisposition.ConsumeAsFraming, true, "Always", capture, codec,
                string.Empty, SettlementFile, SettlementFile, string.Empty);

        private static FieldSpec SettlementOperation(Type type, string condition, string capture, string codec, string effect) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedCraftOperation,
                StateFieldDisposition.ConsumeAsAdmittedOperation, true, condition, capture, codec,
                effect, SettlementFile, SettlementFile, SettlementSinkFile);

        private static Dictionary<string, string> BuildSettlementPhysical()
        {
            var physical = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> property in SettlementProperties())
                physical.Add("<" + property.Key + ">k__BackingField", property.Value);
            return physical;
        }

        private static void ValidateContainerDeltaConstructor(string payloadId, Type recordType,
            List<StateFieldDiagnostic> diagnostics)
        {
            string[] signature =
            {
                "System.UInt32", "System.Byte", "System.UInt64", "System.UInt16", "System.UInt32", "System.String",
                "System.Int64", "System.String", "System.String", "System.Single", "System.Single", "System.Single",
                "System.Byte", "GraveyardKeeperCoop.Multiplayer.CraftContainerEntry[]", "System.UInt64", "System.Byte",
                "System.Byte"
            };
            ConstructorInfo[] constructors = recordType == null ? new ConstructorInfo[0] : recordType.GetConstructors(
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            bool exact = constructors.Length == 1 && constructors[0].IsAssembly;
            if (exact)
            {
                ParameterInfo[] parameters = constructors[0].GetParameters();
                exact = parameters.Length == signature.Length;
                for (int i = 0; exact && i < parameters.Length; i++)
                    exact = string.Equals(parameters[i].ParameterType.FullName, signature[i], StringComparison.Ordinal);
            }
            if (!exact)
                diagnostics.Add(Diagnostic(payloadId, ".ctor", "the exact internal record constructor signature changed"));
        }

        private static Dictionary<string, FieldSpec> BuildContainerDeltaFields()
        {
            var fields = new Dictionary<string, FieldSpec>(StringComparer.Ordinal);
            fields.Add("Sequence", ContainerDeltaFraming(typeof(uint), "Sequence = sequence;", "uint sequence = reader.ReadUInt32();"));
            fields.Add("Subtype", ContainerDeltaFraming(typeof(byte), "Subtype = subtype;", "byte subtype = reader.ReadByte();"));
            fields.Add("OperationId", ContainerDeltaOperation(typeof(ulong), "Subtype == 12 || Subtype == 13", "OperationId = operationId;",
                "ulong operationId = reader.ReadUInt64();", "hostCore.Receive("));
            fields.Add("Iteration", ContainerDeltaOperation(typeof(ushort), "Subtype == 12 || Subtype == 13", "Iteration = iteration;",
                "ushort iteration = reader.ReadUInt16();", "hostCore.Receive("));
            fields.Add("LeaseRevision", ContainerDeltaOperation(typeof(uint), "Subtype == 12", "LeaseRevision = leaseRevision;",
                "revision = reader.ReadUInt32();", "hostCore.Receive("));
            fields.Add("CraftId", ContainerDeltaOperation(typeof(string), "Subtype == 12", "CraftId = craftId;",
                "craftId = ReadBoundedText(reader, MaxRecipeBytes);", "hostCore.Receive("));
            fields.Add("UniqueId", ContainerDeltaOperation(typeof(long), "Subtype == 12", "UniqueId = uniqueId;",
                "uniqueId = reader.ReadInt64();", "hostCore.Receive("));
            fields.Add("ObjId", ContainerDeltaOperation(typeof(string), "Subtype == 12", "ObjId = objId;",
                "objId = ReadBoundedText(reader, MaxTextBytes);", "hostCore.Receive("));
            fields.Add("CustomTag", ContainerDeltaOperation(typeof(string), "Subtype == 12", "CustomTag = customTag;",
                "tag = ReadBoundedText(reader, MaxTextBytes);", "hostCore.Receive("));
            fields.Add("PosX", ContainerDeltaOperation(typeof(float), "Subtype == 12", "PosX = x;",
                "x = CraftSnapshotCodec.ReadFloat(reader);", "hostCore.Receive("));
            fields.Add("PosY", ContainerDeltaOperation(typeof(float), "Subtype == 12", "PosY = y;",
                "y = CraftSnapshotCodec.ReadFloat(reader);", "hostCore.Receive("));
            fields.Add("PosZ", ContainerDeltaOperation(typeof(float), "Subtype == 12", "PosZ = z;",
                "z = CraftSnapshotCodec.ReadFloat(reader);", "hostCore.Receive("));
            fields.Add("Kind", ContainerDeltaOperation(typeof(byte), "Subtype == 12", "Kind = kind;",
                "kind = reader.ReadByte();", "hostCore.Receive("));
            fields.Add("Entries", ContainerDeltaOperationNamed("GraveyardKeeperCoop.Multiplayer.CraftContainerEntry[]", "Subtype == 12", "Entries = entries;",
                "list.Add(ReadEntry(reader));", "hostCore.Receive("));
            fields.Add("TargetSteamId", ContainerDeltaOperation(typeof(ulong), "Subtype == 13", "TargetSteamId = targetSteamId;",
                "target = reader.ReadUInt64();", "hostCore.Receive("));
            fields.Add("Outcome", ContainerDeltaOperation(typeof(byte), "Subtype == 13", "Outcome = outcome;",
                "outcome = reader.ReadByte();", "hostCore.Receive("));
            fields.Add("Refusal", ContainerDeltaOperation(typeof(byte), "Subtype == 13", "Refusal = refusal;",
                "refusal = reader.ReadByte();", "hostCore.Receive("));
            return fields;
        }

        private static FieldSpec ContainerDeltaFraming(Type type, string capture, string codec) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                StateFieldDisposition.ConsumeAsFraming, true, "Always", capture, codec,
                string.Empty, ContainerDeltaFile, ContainerDeltaFile, string.Empty);

        private static FieldSpec ContainerDeltaOperationNamed(string typeName, string condition, string capture, string codec, string effect) =>
            new FieldSpec(typeName, StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedCraftOperation,
                StateFieldDisposition.ConsumeAsAdmittedOperation, true, condition, capture, codec,
                effect, ContainerDeltaFile, ContainerDeltaFile, ContainerDeltaSinkFile);

        private static FieldSpec ContainerDeltaOperation(Type type, string condition, string capture, string codec, string effect) =>
            new FieldSpec(type, StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedCraftOperation,
                StateFieldDisposition.ConsumeAsAdmittedOperation, true, condition, capture, codec,
                effect, ContainerDeltaFile, ContainerDeltaFile, ContainerDeltaSinkFile);

        private static Dictionary<string, string> BuildContainerDeltaPhysical()
        {
            var physical = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> property in ContainerDeltaProperties())
                physical.Add("<" + property.Key + ">k__BackingField", property.Value);
            return physical;
        }

        private static SourceClaim[] BuildVariantEvidence()
        {
            var claims = new List<SourceClaim>();
            void AddClaim(string payload, string field, string file, string token) =>
                claims.Add(new SourceClaim(payload, field, file, token));
            string envelope = StateFieldManifest.CraftMessagePayloadId;
            string evt = StateFieldManifest.CraftEventPayloadId;

            AddClaim(envelope, "payload", MessageFile, "writer.Write((byte)0x47); writer.Write((byte)0x43); writer.Write((byte)0x52); writer.Write((byte)0x46);");
            AddClaim(envelope, "payload", MessageFile, "writer.Write(Version); writer.Write(lobbyId); writer.Write(hostId); writer.Write(epoch); writer.Write(actorId);");
            AddClaim(envelope, "Sequence", MessageFile, "sequence = snapshot.Sequence; return true;");
            AddClaim(envelope, "Subtype", MessageFile, "sequence = incoming.Sequence; subtype = incoming.Subtype; return true;");
            AddClaim(envelope, "payload", MessageFile, "writer.Write(frozen); writer.Flush();");

            AddClaim(evt, "Sequence", SessionFile, "writer.Write(PayloadVersion); writer.Write(subtype); writer.Write(sequence);");
            AddClaim(evt, "finalState", SyncFile,
                "bool sent = SendCraftEvent(context, SubCraftFinished, bw =>\n            {\n                WriteCompletionFields(bw, craft.id, completion.LeaseRevision, completion.UniqueId, completion.ObjId,");
            AddClaim(evt, "IsWorkContinuation", SyncFile,
                "bool sent = SendCraftEvent(target.Context, SubAuthorityClaim, bw =>\n            {\n                WriteStationIdentity(bw, craft);\n                bw.Write(craftId);\n                bw.Write(isWorkContinuation);");
            AddClaim(evt, "CraftId", SyncFile,
                "return SendCraftEvent(target.Context, SubAuthorityRelease, bw =>\n            {\n                WriteStationIdentity(bw, craft);\n                bw.Write(craftId);");
            // Retired (decision 58): the lease request and decision frames have no writer in play. Their readers stay,
            // and a received request frame is refused (HandleLeaseRequest) and so is a decision frame (HandleLeaseDecision).
            AddClaim(evt, "UniqueId", SyncFile,
                "writer.Write(wgo.unique_id);\n            writer.Write(wgo.obj_id ?? string.Empty);\n            writer.Write(wgo.custom_tag ?? string.Empty);\n            Vector3 position = wgo.transform.position;\n            writer.Write(position.x);\n            writer.Write(position.y);\n            writer.Write(position.z);");

            AddClaim(evt, "RequestId", EventFile, "if (subtype == 5)\n                    {\n                        target = reader.ReadUInt64(); request = reader.ReadUInt32();");
            AddClaim(evt, "RequestId", EventFile, "if (subtype == 4) request = reader.ReadUInt32();\n                        uniqueId = reader.ReadInt64();");
            AddClaim(evt, "LeaseRevision", EventFile, "if (subtype == 1)\n                        { craftId = CraftSnapshotCodec.ReadString(reader); revision = reader.ReadUInt32(); }");
            AddClaim(evt, "Granted", EventFile, "granted = CraftSnapshotCodec.ReadBool(reader); reason = CraftSnapshotCodec.ReadString(reader);");
            AddClaim(evt, "finalState", EventFile, "if (CraftSnapshotCodec.ReadBool(reader)) final = CraftSnapshotCodec.ReadEntry(reader);");
            AddClaim(evt, "IsWorkContinuation", EventFile, "if (subtype == 2) continuation = CraftSnapshotCodec.ReadBool(reader);");

            AddClaim(evt, "CraftId", SyncFile, "CraftDefinition craft = balance?.GetDataOrNull<CraftDefinition>(craftId);");
            AddClaim(evt, "LeaseRevision", SyncFile, "leaseRevision, craftId, out var authority)");
            AddClaim(evt, "UniqueId", SyncFile, "TryResolveCraftEventTarget(context, identity, out var wgo, out _, out var target)");
            AddClaim(evt, "CraftId", SyncFile, "CraftDefinition claimedCraft = string.IsNullOrEmpty(craftId)");
            AddClaim(evt, "IsWorkContinuation", SyncFile, "continuation={isWorkContinuation}");
            AddClaim(evt, "UniqueId", SyncFile, "remoteCraftAuthority[canonicalId] = senderID.m_SteamID;");
            AddClaim(evt, "CraftId", SyncFile, "craft.current_craft.id != craftId");
            AddClaim(evt, "UniqueId", SyncFile, "remoteCraftAuthority.Remove(wgo.unique_id);");
            AddClaim(evt, "CraftId", "Multiplayer/Gameplay/CraftSync.LeaseHold.cs", "requestedCraft = string.IsNullOrEmpty(craftId) ? null");
            AddClaim(evt, "TargetSteamId", SyncFile, "RefuseLegacyLeaseFrame(senderID, \"decision\");");
            AddClaim(evt, "RequestId", SyncFile, "pending.RequestId != requestId");
            AddClaim(evt, "LeaseRevision", SyncFile, "Revision = revision,");
            AddClaim(evt, "Granted", SyncFile, "if (granted && (revision == 0U || revision == uint.MaxValue)) return;");
            AddClaim(evt, "Reason", SyncFile, "reason == CraftIdentityExhaustedReason");
            AddClaim(evt, "CraftId", SyncFile,
                "private void HandleCraftFinished(\n            CSteamID senderID,\n            BinaryReader reader,\n            CraftSnapshotContext context)");
            AddClaim(evt, "UniqueId", SyncFile,
                "string craftId = BoundedBinaryReads.ReadString(reader);\n            uint leaseRevision = reader.ReadUInt32();\n            var identity = new CraftStateEntry\n            {\n                UniqueId = reader.ReadInt64(),\n                ObjId = BoundedBinaryReads.ReadString(reader),\n                CustomTag = BoundedBinaryReads.ReadString(reader),\n                PosX = reader.ReadSingle(),\n                PosY = reader.ReadSingle(),\n                PosZ = reader.ReadSingle()\n            };\n            ulong operationId = reader.ReadUInt64();\n            ushort iteration = reader.ReadUInt16();\n            CraftStateEntry finalState = reader.ReadBoolean() ? ReadEntry(reader) : null;");
            AddClaim(evt, "LeaseRevision", SyncFile,
                "CraftCompletionAuthority.TryCapture(context, target, uniqueId, senderID.m_SteamID,\n                    leaseRevision, craftId, out var authority)");
            AddClaim(evt, "finalState", SyncFile, "if (wgo != null && finalState != null)");
            AddClaim(evt, "IsWorkContinuation", SyncFile,
                "private void HandleAuthorityClaim(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)\n        {\n            long uniqueId = reader.ReadInt64();\n            string objId = BoundedBinaryReads.ReadString(reader);\n            string customTag = BoundedBinaryReads.ReadString(reader);\n            var position = new Vector3(\n                reader.ReadSingle(),\n                reader.ReadSingle(),\n                reader.ReadSingle());\n            string craftId = BoundedBinaryReads.ReadString(reader);\n            bool isWorkContinuation = reader.ReadBoolean();");
            AddClaim(evt, "UniqueId", SyncFile, "long canonicalId = wgo?.unique_id ?? 0L;");
            AddClaim(evt, "CraftId", SyncFile,
                "private void HandleAuthorityRelease(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)\n        {\n            long uniqueId = reader.ReadInt64();\n            string objId = BoundedBinaryReads.ReadString(reader);\n            string customTag = BoundedBinaryReads.ReadString(reader);\n            var position = new Vector3(\n                reader.ReadSingle(),\n                reader.ReadSingle(),\n                reader.ReadSingle());\n            string craftId = BoundedBinaryReads.ReadString(reader);");
            AddClaim(evt, "RequestId", SyncFile,
                "private void HandleLeaseRequest(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)\n        {\n            // The request frame is retired from play (decision 58): the host decides a request only on the route.\n            RefuseLegacyLeaseFrame(senderID, \"request\");\n        }");
            AddClaim(evt, "Reason", SyncFile,
                "private void HandleLeaseDecision(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)\n        {\n            // The decision frame is retired from play (decision 58): the answer comes on the host command route.\n            RefuseLegacyLeaseFrame(senderID, \"decision\");\n        }");
            AddClaim(evt, "Intent", EventFile, "if (subtype == 4) { intent = reader.ReadByte(); if (intent > 1) return false; }");
            AddClaim(evt, "CheckpointRevision", EventFile, "if (subtype == 2 && !ReadClaimTail(reader, continuation, out checkpointRevision, out durabilityIndex, out claimAmount, out operationId, out documents)) return false;");
            AddClaim(evt, "CheckpointRevision", SyncFile, "CraftEventCodec.WriteClaimTail(bw, tail.Revision, tail.DurabilityIndex, tail.Amount, operationId, tail.Documents);");
            AddClaim(evt, "CheckpointRevision", SyncFile, "if (!CraftEventCodec.ReadClaimTail(reader, isWorkContinuation, out uint claimRevision, out byte claimDurabilityIndex, out ushort claimAmount, out ulong claimOperationId, out byte[][] claimDocuments)) return;");
            AddClaim(evt, "OperationId", EventFile, "if (subtype == 2 && !ReadClaimTail(reader, continuation, out checkpointRevision, out durabilityIndex, out claimAmount, out operationId, out documents)) return false;");
            AddClaim(evt, "OperationId", SyncFile, "CraftEventCodec.WriteClaimTail(bw, tail.Revision, tail.DurabilityIndex, tail.Amount, operationId, tail.Documents);");
            AddClaim(evt, "OperationId", SyncFile, "if (!CraftEventCodec.ReadClaimTail(reader, isWorkContinuation, out uint claimRevision, out byte claimDurabilityIndex, out ushort claimAmount, out ulong claimOperationId, out byte[][] claimDocuments)) return;");

            string settlement = StateFieldManifest.CraftSettlementPayloadId;
            AddClaim(settlement, "Sequence", SessionFile, "writer.Write(PayloadVersion); writer.Write(subtype); writer.Write(sequence);");
            AddClaim(settlement, "Sequence", SettlementFile, "if (reader.ReadByte() != CraftSnapshotCodec.PayloadVersion) return false;");
            AddClaim(settlement, "RequestId", SettlementFile, "if (subtype == SubVerdict)\n                    {\n                        target = reader.ReadUInt64(); request = reader.ReadUInt32();");
            AddClaim(settlement, "OrderId", SettlementFile, "else if (subtype == SubResult)\n                    {\n                        order = reader.ReadUInt32(); uniqueId = reader.ReadInt64();");
            AddClaim(settlement, "RequesterSteamId", SettlementFile, "{ revision = reader.ReadUInt32(); requester = reader.ReadUInt64(); }");
            AddClaim(settlement, "Flags", SettlementFile, "craftId = ReadString(reader, MaxRecipeBytes); amount = reader.ReadInt32();");
            AddClaim(settlement, "OperationId", SettlementSinkFile, "bw.Write(operationId);\n                if (!target.IsCurrent() || craft.current_craft != recipe || craft.craft_amount != amount)");
            AddClaim(settlement, "RequestId", SettlementSinkFile, "bool sent = SendCraftEvent(target.Context, SubSettleRequest, bw =>\n            {\n                bw.Write(requestId);\n                WriteStationIdentity(bw, craft);\n                bw.Write(recipeId);\n                bw.Write(amount);\n                bw.Write(flags);");
            AddClaim(settlement, "OrderId", SettlementSinkFile, "return SendCraftEvent(context, SubSettleOrder, bw =>\n            {\n                bw.Write(settlement.Payer);\n                bw.Write(settlement.OrderId);\n                WriteSettlementStation(bw, settlement.Station);\n                bw.Write(settlement.RecipeId);\n                bw.Write(settlement.Amount);\n                bw.Write(settlement.Job.StartLeaseRevision);\n                bw.Write(settlement.Requester);\n                bw.Write(settlement.Flags);");
            AddClaim(settlement, "Outcome", SettlementSinkFile, "return SendCraftEvent(context, SubSettleResult, bw =>\n            {\n                bw.Write(job.OrderId);\n                bw.Write(job.Station.UniqueId);\n                bw.Write(job.LeaseRevision);\n                bw.Write(result.Outcome);\n                bw.Write((byte)Math.Min(result.Credited, CraftSettlementCodec.MaxCredited));\n                bw.Write(result.Overflow);\n                bw.Write(result.RefundOpId);");
            AddClaim(settlement, "Reason", SettlementSinkFile, "SendCraftEvent(context, SubSettleVerdict, bw =>\n            {\n                bw.Write(requester);\n                bw.Write(requestId);\n                bw.Write(uniqueId);\n                bw.Write(outcome);\n                bw.Write(leaseRevision);\n                bw.Write(reason ?? string.Empty);");
            AddClaim(settlement, "RequestId", SettlementSinkFile, "private void HandleSettleRequest(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)\n        {\n            uint requestId = reader.ReadUInt32();\n            long uniqueId = reader.ReadInt64();\n            string objId = BoundedBinaryReads.ReadString(reader);\n            string customTag = BoundedBinaryReads.ReadString(reader);\n            var position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());\n            string craftId = BoundedBinaryReads.ReadString(reader);\n            int amount = reader.ReadInt32();\n            byte flags = reader.ReadByte();");
            AddClaim(settlement, "OrderId", SettlementSinkFile, "private void HandleSettleOrder(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)\n        {\n            ulong targetSteamId = reader.ReadUInt64();\n            uint orderId = reader.ReadUInt32();\n            long uniqueId = reader.ReadInt64();\n            string objId = BoundedBinaryReads.ReadString(reader);\n            string customTag = BoundedBinaryReads.ReadString(reader);\n            var position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());\n            string craftId = BoundedBinaryReads.ReadString(reader);\n            int amount = reader.ReadInt32();\n            uint leaseRevision = reader.ReadUInt32();\n            ulong requester = reader.ReadUInt64();\n            byte flags = reader.ReadByte();");
            AddClaim(settlement, "Outcome", SettlementSinkFile, "private void HandleSettleResult(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)\n        {\n            uint orderId = reader.ReadUInt32();\n            long uniqueId = reader.ReadInt64();\n            uint leaseRevision = reader.ReadUInt32();\n            byte outcome = reader.ReadByte();\n            byte credited = reader.ReadByte();\n            byte overflow = reader.ReadByte();\n            ulong refundOpId = reader.ReadUInt64();");
            AddClaim(settlement, "Reason", SettlementSinkFile, "private void HandleSettleVerdict(CSteamID senderID, BinaryReader reader, CraftSnapshotContext context)\n        {\n            ulong targetSteamId = reader.ReadUInt64();\n            uint requestId = reader.ReadUInt32();\n            long uniqueId = reader.ReadInt64();\n            byte outcome = reader.ReadByte();\n            uint revision = reader.ReadUInt32();\n            string reason = BoundedBinaryReads.ReadString(reader);");
            AddClaim(settlement, "CustodyId", SettlementFile, "if (orderShaped) custody = ReadOrderCustodyId(reader);");
            AddClaim(settlement, "DurabilityIndex", SettlementFile, "if (subtype == SubRestore) ReadRestoreTail(reader, out durabilityIndex, out durabilityCredit, out documents);");
            AddClaim(settlement, "DurabilityCredit", SettlementFile, "if (subtype == SubRestore) ReadRestoreTail(reader, out durabilityIndex, out durabilityCredit, out documents);");
            AddClaim(settlement, "Documents", SettlementFile, "if (subtype == SubRestore) ReadRestoreTail(reader, out durabilityIndex, out durabilityCredit, out documents);");
            AddClaim(settlement, "DurabilityIndex", SettlementSinkFile, "CraftSettlementCodec.TryWriteRestoreTail(bw, record.DurabilityIndex, record.DurabilityCredit, documents);");
            AddClaim(settlement, "DurabilityCredit", SettlementSinkFile, "CraftSettlementCodec.TryWriteRestoreTail(bw, record.DurabilityIndex, record.DurabilityCredit, documents);");
            AddClaim(settlement, "Documents", SettlementSinkFile, "CraftSettlementCodec.TryWriteRestoreTail(bw, record.DurabilityIndex, record.DurabilityCredit, documents);");
            AddClaim(settlement, "CustodyId", SettlementSinkFile, "CraftSettlementCodec.WriteOrderCustodyId(bw, settlement.CustodyId);");
            string containerDelta = StateFieldManifest.CraftContainerDeltaPayloadId;
            AddClaim(containerDelta, "Sequence", ContainerDeltaFile, "writer.Write(Version); writer.Write(SubRequest); writer.Write(sequence);");
            AddClaim(containerDelta, "Sequence", ContainerDeltaFile, "if (reader.ReadByte() != Version) return false;");
            AddClaim(containerDelta, "OperationId", ContainerDeltaFile, "ulong operationId = reader.ReadUInt64();");
            AddClaim(containerDelta, "Entries", ContainerDeltaFile, "for (int i = 0; i < count; i++) list.Add(ReadEntry(reader));");
            AddClaim(containerDelta, "TargetSteamId", ContainerDeltaFile, "target = reader.ReadUInt64();");
            AddClaim(containerDelta, "Refusal", ContainerDeltaFile, "refusal = reader.ReadByte();");
            AddClaim(containerDelta, "Entries", ContainerDeltaSinkFile, "CraftContainerDeltaHostCore");
            AddClaim(containerDelta, "OperationId", ContainerDeltaSinkFile, "hostCore.Receive(");
            return claims.ToArray();
        }

        private static Dictionary<string, FieldSpec> FieldsFor(string payloadId) =>
            IsMessagePayload(payloadId) ? MessageFields : IsEventPayload(payloadId) ? EventFields
                : IsSettlementPayload(payloadId) ? SettlementFields
                : IsContainerDeltaPayload(payloadId) ? ContainerDeltaFields : null;
        private static Dictionary<string, string> PhysicalFieldsFor(string payloadId) =>
            IsMessagePayload(payloadId) ? MessagePhysical : IsEventPayload(payloadId) ? EventPhysical
                : IsSettlementPayload(payloadId) ? SettlementPhysical
                : IsContainerDeltaPayload(payloadId) ? ContainerDeltaPhysical : null;
        private static bool IsSettlementPayload(string payloadId) => string.Equals(payloadId?.Trim(),
            StateFieldManifest.CraftSettlementPayloadId, StringComparison.OrdinalIgnoreCase);
        private static bool IsMessagePayload(string payloadId) => string.Equals(payloadId?.Trim(),
            StateFieldManifest.CraftMessagePayloadId, StringComparison.OrdinalIgnoreCase);
        private static bool IsEventPayload(string payloadId) => string.Equals(payloadId?.Trim(),
            StateFieldManifest.CraftEventPayloadId, StringComparison.OrdinalIgnoreCase);
        private static bool IsContainerDeltaPayload(string payloadId) => string.Equals(payloadId?.Trim(),
            StateFieldManifest.CraftContainerDeltaPayloadId, StringComparison.OrdinalIgnoreCase);

        private static StateFieldDiagnostic Diagnostic(string payloadId, string fieldName, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                payloadId, fieldName, message);
    }
}
