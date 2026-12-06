using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent ownership and CLR-shape vocabulary for the existing
    /// InventorySync v2 frame. It pins every mutable record member and the
    /// nested three-float position value; it does not grant proposal authority
    /// or certify Steam transport delivery or live-game behavior.
    /// </summary>
    internal static class InventorySnapshotV2WireProtocolVocabulary
    {
        private const BindingFlags DeclaredInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags AllInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic;

        private const string ManagerFile = "Multiplayer/Gameplay/InventorySync.cs";
        private const string SendFile = "Multiplayer/Gameplay/InventorySync.SnapshotSend.cs";
        private const string CaptureFile = "Multiplayer/Gameplay/InventorySync.SnapshotCapture.cs";
        private const string CodecFile = "Multiplayer/Gameplay/InventorySnapshotV2Codec.cs";
        private const string ReceiveFile = "Multiplayer/Gameplay/InventorySync.SnapshotReceive.cs";
        private const string ApplyFile = "Multiplayer/Gameplay/InventorySync.SnapshotApply.cs";
        private const string SnapshotTypeName =
            "GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec+Snapshot";
        private const string WgoEntryTypeName =
            "GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec+WgoEntry";
        private const string DropEntryTypeName =
            "GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec+DropEntry";
        private const string Vector3TypeName =
            "GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec+Vector3Value";

        private sealed class FieldSpec
        {
            internal FieldSpec(string name, Type type, string nestedTypeName,
                string nestedListElementTypeName, StateOwnershipKind owner,
                StateFieldLane lane, StateFieldDisposition disposition, bool serialized,
                string capture, string codec, string install = "", string condition = "Always",
                string captureFile = null)
            {
                Name = name;
                Type = type;
                NestedTypeName = nestedTypeName;
                NestedListElementTypeName = nestedListElementTypeName;
                Owner = owner;
                Lane = lane;
                Disposition = disposition;
                Serialized = serialized;
                Capture = capture;
                Codec = codec;
                Install = install;
                Condition = condition;
                CaptureFile = captureFile ?? InventorySnapshotV2WireProtocolVocabulary.CaptureFile;
            }

            internal string Name { get; }
            internal Type Type { get; }
            internal string NestedTypeName { get; }
            internal string NestedListElementTypeName { get; }
            internal StateOwnershipKind Owner { get; }
            internal StateFieldLane Lane { get; }
            internal StateFieldDisposition Disposition { get; }
            internal bool Serialized { get; }
            internal string Capture { get; }
            internal string Codec { get; }
            internal string Install { get; }
            internal string Condition { get; }
            internal string CaptureFile { get; }
        }

        private sealed class RecordSpec
        {
            internal RecordSpec(string payloadId, string typeName, params FieldSpec[] fields)
            {
                PayloadId = payloadId;
                TypeName = typeName;
                Fields = fields;
            }

            internal string PayloadId { get; }
            internal string TypeName { get; }
            internal FieldSpec[] Fields { get; }
        }

        private static readonly RecordSpec[] Records = BuildRecords();
        private static readonly Dictionary<string, RecordSpec> RecordsByPayload = IndexRecords();
        private static readonly object VectorShapeSync = new object();
        private static readonly Dictionary<Type, StateFieldDiagnostic[]> VectorShapeVerdicts =
            new Dictionary<Type, StateFieldDiagnostic[]>();

        internal static bool IsPayload(string payloadId) => SpecFor(payloadId) != null;

        internal static bool IsField(string payloadId, string fieldName)
        {
            RecordSpec spec = SpecFor(payloadId);
            if (spec == null) return false;
            for (int index = 0; index < spec.Fields.Length; index++)
                if (string.Equals(spec.Fields[index].Name, fieldName, StringComparison.Ordinal))
                    return true;
            return false;
        }

        internal static bool EnsureAllCoverage()
        {
            Assembly assembly = typeof(InventorySnapshotV2WireProtocolVocabulary).Assembly;
            return EnsureAllCoverage(
                ResolveType(assembly, SnapshotTypeName),
                ResolveType(assembly, WgoEntryTypeName),
                ResolveType(assembly, DropEntryTypeName),
                ResolveType(assembly, Vector3TypeName));
        }

        internal static bool EnsureAllCoverage(
            Type snapshotType,
            Type wgoEntryType,
            Type dropEntryType,
            Type vector3Type)
        {
            if (!MatchesExactType(snapshotType, SnapshotTypeName) ||
                !MatchesExactType(wgoEntryType, WgoEntryTypeName) ||
                !MatchesExactType(dropEntryType, DropEntryTypeName) ||
                !MatchesExactType(vector3Type, Vector3TypeName))
                return false;
            bool snapshot = StateFieldRecordGuard.EnsureCoverage(
                StateFieldManifest.InventorySnapshotPayloadId, snapshotType);
            bool wgo = StateFieldRecordGuard.EnsureCoverage(
                StateFieldManifest.InventoryWgoEntryPayloadId, wgoEntryType);
            bool drop = StateFieldRecordGuard.EnsureCoverage(
                StateFieldManifest.InventoryDropEntryPayloadId, dropEntryType);
            StateFieldDiagnostic[] vectorDiagnostics = ValidateVector3TypeCached(vector3Type);
            return snapshot && wgo && drop && vectorDiagnostics.Length == 0;
        }

        private static StateFieldDiagnostic[] ValidateVector3TypeCached(Type vector3Type)
        {
            lock (VectorShapeSync)
            {
                if (VectorShapeVerdicts.TryGetValue(vector3Type, out StateFieldDiagnostic[] cached))
                    return (StateFieldDiagnostic[])cached.Clone();
            }

            StateFieldDiagnostic[] diagnostics = ValidateVector3Type(vector3Type);
            lock (VectorShapeSync)
                VectorShapeVerdicts[vector3Type] = (StateFieldDiagnostic[])diagnostics.Clone();
            return diagnostics;
        }

        internal static string[] GetExpectedPhysicalFields(Type recordType)
        {
            RecordSpec spec = SpecFor(recordType);
            if (spec == null) return Array.Empty<string>();
            var names = new string[spec.Fields.Length];
            for (int index = 0; index < spec.Fields.Length; index++)
                names[index] = spec.Fields[index].Name;
            Array.Sort(names, StringComparer.Ordinal);
            return names;
        }

        internal static string[] GetExpectedVector3Fields() => new[] { "X", "Y", "Z" };

        internal static StateFieldDiagnostic[] ValidateManifest(
            string payloadId, IList<StateFieldRule> rules)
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
                            "inventory v2 logical member is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }
            }

            foreach (FieldSpec expected in spec.Fields)
            {
                if (!actual.TryGetValue(expected.Name, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, expected.Name, "the independently pinned inventory v2 record requires this logical member"));
                    continue;
                }

                if (rule.Ownership != expected.Owner || rule.Lane != expected.Lane ||
                    rule.Disposition != expected.Disposition || rule.Serialized != expected.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.InventorySnapshotV2WireField ||
                    !string.Equals(rule.AnchorName, expected.Name, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureToken, expected.Capture, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureFile, expected.CaptureFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecToken, expected.Codec, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecFile, CodecFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallToken, expected.Install, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallFile, string.IsNullOrEmpty(expected.Install) ? string.Empty : ManagerFile,
                        StringComparison.Ordinal) ||
                    !string.Equals(rule.SerializationCondition, expected.Condition, StringComparison.Ordinal))
                {
                    diagnostics.Add(Diagnostic(payloadId, expected.Name,
                        "owner, lane, disposition, serialization, condition or capture/codec/install evidence differs from the independent inventory v2 vocabulary"));
                }
                actual.Remove(expected.Name);
            }

            foreach (KeyValuePair<string, StateFieldRule> unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key,
                    "logical member is outside the independently pinned inventory v2 vocabulary"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(Type recordType)
        {
            RecordSpec spec = SpecFor(recordType);
            if (spec == null)
            {
                string payload = PayloadForTypeName(recordType);
                return new[] { Diagnostic(payload, recordType?.FullName ?? string.Empty,
                    "runtime type is not one of the exact inventory v2 wire records") };
            }

            var diagnostics = new List<StateFieldDiagnostic>();
            if (!recordType.IsClass || !recordType.IsNestedAssembly || !recordType.IsSealed ||
                recordType.IsAbstract || recordType.BaseType != typeof(object))
            {
                diagnostics.Add(Diagnostic(spec.PayloadId, recordType.Name,
                    "runtime type is not the pinned internal sealed inventory v2 record class"));
            }

            var fields = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            foreach (FieldInfo field in recordType.GetFields(DeclaredInstance))
            {
                if (fields.ContainsKey(field.Name))
                    diagnostics.Add(Diagnostic(spec.PayloadId, field.Name,
                        "inventory v2 record declares a duplicate physical field"));
                else fields.Add(field.Name, field);
            }

            if (fields.Count != spec.Fields.Length)
                diagnostics.Add(Diagnostic(spec.PayloadId, recordType.Name,
                    "inventory v2 physical field count differs from the independent exact schema"));

            foreach (FieldSpec expected in spec.Fields)
            {
                if (!fields.TryGetValue(expected.Name, out FieldInfo field))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        spec.PayloadId, expected.Name, "the exact inventory v2 physical field is missing"));
                    continue;
                }
                if (!field.IsPublic || field.IsStatic || field.IsInitOnly || field.IsLiteral ||
                    !FieldTypeMatches(field.FieldType, expected, recordType.Assembly))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        spec.PayloadId, expected.Name,
                        "inventory v2 field visibility, mutability or exact CLR type changed"));
            }

            foreach (KeyValuePair<string, FieldInfo> actual in fields)
                if (!HasField(spec, actual.Key))
                    diagnostics.Add(Diagnostic(spec.PayloadId, actual.Key,
                        "physical field is outside the independently pinned inventory v2 schema"));

            if (recordType.GetProperties(AllInstance).Length != 0)
                diagnostics.Add(Diagnostic(spec.PayloadId, recordType.Name,
                    "inventory v2 records use fields only; logical properties are not part of the wire schema"));

            foreach (MethodInfo method in recordType.GetMethods(DeclaredInstance))
                if (!method.IsSpecialName)
                    diagnostics.Add(Diagnostic(spec.PayloadId, method.Name,
                        "inventory v2 record declares a method outside the pinned wire DTO schema"));

            if (spec.TypeName == WgoEntryTypeName || spec.TypeName == DropEntryTypeName)
                diagnostics.AddRange(ValidateVector3Type(
                    ResolveType(recordType.Assembly, Vector3TypeName)));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateVector3Type(Type vectorType)
        {
            const string payload = StateFieldManifest.InventoryWgoEntryPayloadId;
            var diagnostics = new List<StateFieldDiagnostic>();
            if (!MatchesExactType(vectorType, Vector3TypeName) ||
                !vectorType.IsValueType || !vectorType.IsNestedAssembly ||
                vectorType.IsEnum || vectorType.IsPrimitive)
            {
                diagnostics.Add(Diagnostic(payload, vectorType?.FullName ?? string.Empty,
                    "position must use the exact nested inventory Vector3Value value type"));
                return diagnostics.ToArray();
            }

            var fields = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            foreach (FieldInfo field in vectorType.GetFields(DeclaredInstance))
            {
                if (fields.ContainsKey(field.Name))
                    diagnostics.Add(Diagnostic(payload, field.Name,
                        "Vector3Value declares a duplicate physical component"));
                else fields.Add(field.Name, field);
            }
            string[] expected = GetExpectedVector3Fields();
            if (fields.Count != expected.Length)
                diagnostics.Add(Diagnostic(payload, vectorType.Name,
                    "Vector3Value must contain exactly three physical components"));
            for (int index = 0; index < expected.Length; index++)
            {
                string name = expected[index];
                if (!fields.TryGetValue(name, out FieldInfo field))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        payload, name, "the exact Vector3Value component is missing"));
                    continue;
                }
                if (!field.IsPublic || field.IsStatic || field.IsInitOnly || field.IsLiteral ||
                    field.FieldType != typeof(float))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        payload, name, "Vector3Value components must be public mutable System.Single fields"));
            }
            foreach (KeyValuePair<string, FieldInfo> actual in fields)
                if (Array.IndexOf(expected, actual.Key) < 0)
                    diagnostics.Add(Diagnostic(payload, actual.Key,
                        "Vector3Value contains an unclassified component"));
            if (vectorType.GetProperties(AllInstance).Length != 0)
                diagnostics.Add(Diagnostic(payload, vectorType.Name,
                    "Vector3Value uses the exact X/Y/Z fields and no properties"));
            foreach (MethodInfo method in vectorType.GetMethods(DeclaredInstance))
                if (!method.IsSpecialName)
                    diagnostics.Add(Diagnostic(payload, method.Name,
                        "Vector3Value declares a method outside the pinned value type"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> readSource)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            string manager = readSource?.Invoke(ManagerFile);
            string send = readSource?.Invoke(SendFile);
            string capture = readSource?.Invoke(CaptureFile);
            string codec = readSource?.Invoke(CodecFile);
            string receive = readSource?.Invoke(ReceiveFile);
            string apply = readSource?.Invoke(ApplyFile);
            if (manager == null || send == null || capture == null ||
                codec == null || receive == null || apply == null)
            {
                diagnostics.Add(Diagnostic(StateFieldManifest.InventorySnapshotPayloadId, string.Empty,
                    "one or more inventory v2 production files are unavailable"));
                return diagnostics.ToArray();
            }

            RequireMethodTokens(capture, "private InventorySnapshot CaptureSnapshot(",
                StateFieldManifest.InventorySnapshotPayloadId,
                new[] { "Version = PayloadVersion", "OriginSteamId = GetLocalSteamId()", "snapshot.HasToolbar = false",
                    "snapshot.DiagnosticEligibleWgoCount = cheapFingerprints.Count", "snapshot.HasChanges = fullSnapshot",
                    "if (!IsCurrentOrUnscoped(isCurrent))", "CaptureStarted = true",
                    "CaptureComplete = true", "!IsSnapshotCaptureProofPassiveCurrent(captureProof)" },
                diagnostics);
            RequireMethodTokens(send, "private bool SendLocalSnapshotCore(",
                StateFieldManifest.InventorySnapshotPayloadId,
                new[] { "snapshot = CaptureOutgoingSnapshot(", "captureProof",
                    "IsSnapshotCaptureProofCurrentForPhase(captureProof)",
                    "if (!snapshot.HasChanges)", "TryCommitOutgoingSnapshotSequence(",
                    "snapshot.Sequence = reservedSequence",
                    "payload = SerializeSnapshot(snapshot)",
                    "TryBroadcastInventorySyncGuarded(",
                    "TrySendInventorySyncToHostGuarded(",
                    "ApplySnapshotToBaseline(snapshot)",
                    "CompleteSnapshotSendTicket(sendTicket)" }, diagnostics);
            RequireMethodTokens(capture, "private InventorySnapshot CaptureOutgoingSnapshot(",
                StateFieldManifest.InventorySnapshotPayloadId,
                new[] { "return CaptureSnapshot(",
                    "wgo => IsOutgoingSnapshotWgoEligible(" }, diagnostics);
            RequireMethodTokens(capture, "private bool IsOutgoingSnapshotWgoEligible(",
                StateFieldManifest.InventorySnapshotPayloadId,
                new[] { "ClassifyHostOwnedOrdinaryCampaignChestTarget(",
                    "OrdinaryChestTargetClassification.HostOwnedOrdinaryChest",
                    "NativeWgoIdResolver.IsCurrentTarget(targetBinding, wgo)",
                    "locallyMutatedWgoKeys.Remove(key)",
                    "locallyMutatedWgoKeyGenerations.Remove(key)",
                    "classification == OrdinaryChestTargetClassification.NotOrdinaryChest" }, diagnostics);
            RequireMethodTokens(send, "private bool SendLocalSnapshot(",
                StateFieldManifest.InventorySnapshotPayloadId,
                new[] { "TryCaptureLocalOperationAuthority(",
                    "LocalOperationAuthorityKind.InventorySnapshot",
                    "TryBeginLocalOperationInvocation(",
                    "EndLocalOperationInvocation(invocation)" }, diagnostics);
            RequireMethodTokens(send, "private void Update()",
                StateFieldManifest.InventorySnapshotPayloadId,
                new[] { "BeginSnapshotUpdateTick()", "IsSnapshotUpdateTickCurrent(tick)",
                    "hasPendingImmediateSend", "nextSnapshotAttemptAt",
                    "SendLocalSnapshot(" }, diagnostics);
            RequireMethodTokens(send, "internal void FlushNow()",
                StateFieldManifest.InventorySnapshotPayloadId,
                new[] { "BeginSnapshotUpdateTick()", "CanUseInventoryState()",
                    "IsSnapshotUpdateTickCurrent(tick)", "SendImmediateSnapshot(" }, diagnostics);
            RequireMethodTokens(capture, "private static InventoryWgoEntry BuildWgoEntry(",
                StateFieldManifest.InventoryWgoEntryPayloadId,
                new[] { "Key = BuildWgoKey(", "entry.Fingerprint = BuildCheapWgoFingerprint(wgo, isLocalPlayerInventory)",
                    "CaptureSnapshotWgoTarget(captureProof, wgo)",
                    "IsSnapshotCaptureProofRegistryCurrent(captureProof)",
                    "IsSnapshotWgoCapturePinPassiveCurrent(",
                    "pin.SelectorKey",
                    "ItemJson = SerializeCampaignChestAwareWgoRoot(",
                    "SecondaryItemJsons = SerializeCampaignChestAwareWgoSecondary(" }, diagnostics);
            RequireMethodTokens(capture, "private static List<InventoryDropEntry> CaptureDrops(",
                StateFieldManifest.InventoryDropEntryPayloadId,
                new[] { "string itemJson = SerializeItem(", "ItemJson = itemJson",
                    "CaptureSnapshotDropList(captureProof, list, drops)",
                    "IsSnapshotDropCapturePinPassiveCurrent(",
                    "combat.GetSnapshotDropNetId(",
                    "captureProof.LocalSteamId, IsCapturedDropCurrent)",
                    "pin.NetIdCaptured = true",
                    "entry.Fingerprint = BuildDropFingerprint(entry)" }, diagnostics);
            RequireMethodTokens(capture,
                "private static bool IsSnapshotDropCapturePinPassiveCurrent(",
                StateFieldManifest.InventoryDropEntryPayloadId,
                new[] { "IsValidSnapshotDropNetId(pin.NetId)",
                    "ReferenceEquals(CombatSync.Instance, proof.CombatSync)",
                    "proof.CombatSync.IsSnapshotDropRegistrationCurrent(" }, diagnostics);

            RequireMethodTokens(codec, "internal static bool TryEncode(Snapshot snapshot, out byte[] payload)",
                StateFieldManifest.InventorySnapshotPayloadId,
                new[] { "writer.Write(snapshot.Version);", "writer.Write(snapshot.OriginSteamId);",
                    "writer.Write(snapshot.Sequence);", "writer.Write(snapshot.IsFull ? (byte)1 : (byte)0);",
                    "WriteWgoEntry(writer, snapshot.WgoEntries[i]);", "WriteDropEntry(writer, snapshot.Drops[i]);" }, diagnostics);
            RequireMethodTokens(codec, "internal static bool TryDecode(byte[] payload, out Snapshot snapshot)",
                StateFieldManifest.InventorySnapshotPayloadId,
                new[] { "new Snapshot { Version = reader.ReadByte() }",
                    "candidate.OriginSteamId = reader.ReadUInt64()",
                    "candidate.Sequence = reader.ReadUInt32()", "candidate.IsFull = ReadBoolean(reader)",
                    "candidate.WgoEntries.Add(ReadWgoEntry(reader))", "candidate.Drops.Add(ReadDropEntry(reader))" }, diagnostics);

            RequireMethodTokens(receive, "private InventoryBaselineApplyResult ReceiveInventorySnapshot(",
                StateFieldManifest.InventorySnapshotPayloadId,
                new[] { "TryCaptureSnapshotReceiveLease(", "InventorySnapshotV2Admission.TryAdmitDecoded(",
                    "TryValidateSnapshotItemTrees(snapshot)", "TryPrepareSnapshotItems(",
                    "prepared => ApplySnapshot(",
                    "InventorySnapshotV2ReceiveFlow.TryPublish(" }, diagnostics);
            RequireMethodTokens(receive, "private bool TryCaptureSnapshotReceiveLease(",
                StateFieldManifest.InventorySnapshotPayloadId,
                new[] { "InventorySnapshotV2Admission.TryAdmitSender(", "session.LocalActorSteamId",
                    "session.HostSteamId", "authenticatedMember" }, diagnostics);
            RequireMethodTokens(receive, "private bool TryValidateSnapshotItemTrees(InventorySnapshot snapshot)",
                StateFieldManifest.InventorySnapshotPayloadId,
                new[] { "InventorySnapshotV2ReceiveFlow.TryValidateSerializedItems(",
                    "BoundedItemJson.TryValidate(", "ItemOwnershipContext.CampaignWorldState" }, diagnostics);
            RequireMethodTokens(receive, "private bool TryPrepareSnapshotItems(",
                StateFieldManifest.InventorySnapshotPayloadId,
                new[] { "snapshot == null || isCurrent == null || !isCurrent()",
                    "TryDeserializeSnapshotItem(", "targetPassiveCurrent,",
                    "entry.Fingerprint = BuildCheapItemFingerprint(item)" }, diagnostics);
            RequireCallsiteTokens(manager, "private bool ApplySnapshot(",
                StateFieldManifest.InventorySnapshotPayloadId,
                new[] { "=> ApplySnapshotCore(",
                    "snapshot, prepared, receiveLease, requireExactWgoRows" }, diagnostics);
            RequireMethodTokens(apply, "private bool ApplySnapshotCore(",
                StateFieldManifest.InventorySnapshotPayloadId,
                new[] { "!IsSnapshotReceiveOperationCurrent(snapshot, receiveLease)", "ApplyWgoEntry(",
                    "ApplyDrops(snapshot.Drops, prepared.Drops, snapshot, receiveLease)" }, diagnostics);

            return diagnostics.ToArray();
        }

        private static void RequireMethodTokens(string source, string methodToken, string payload,
            string[] tokens, List<StateFieldDiagnostic> diagnostics)
        {
            string body = MethodBody(source, methodToken);
            if (body == null)
            {
                diagnostics.Add(Diagnostic(payload, methodToken,
                    "required inventory v2 method body is missing"));
                return;
            }
            for (int index = 0; index < tokens.Length; index++)
                if (body.IndexOf(tokens[index], StringComparison.Ordinal) < 0)
                    diagnostics.Add(Diagnostic(payload, tokens[index],
                        "required inventory v2 role evidence is not inside its named production method"));
        }

        private static void RequireCallsiteTokens(string source, string methodToken, string payload,
            string[] tokens, List<StateFieldDiagnostic> diagnostics)
        {
            int start = source?.IndexOf(methodToken, StringComparison.Ordinal) ?? -1;
            int end = start < 0 ? -1 : source.IndexOf(';', start + methodToken.Length);
            if (start < 0 || end < 0)
            {
                diagnostics.Add(Diagnostic(payload, methodToken,
                    "required inventory v2 callsite is unavailable"));
                return;
            }
            string callsite = source.Substring(start, end - start + 1);
            for (int index = 0; index < tokens.Length; index++)
                if (callsite.IndexOf(tokens[index], StringComparison.Ordinal) < 0)
                    diagnostics.Add(Diagnostic(payload, tokens[index],
                        "required inventory v2 callsite token is missing from its named production wrapper"));
        }

        private static string MethodBody(string source, string methodToken)
        {
            int method = source.IndexOf(methodToken, StringComparison.Ordinal);
            if (method < 0) return null;
            int open = source.IndexOf('{', method + methodToken.Length);
            if (open < 0) return null;
            int depth = 0;
            bool inString = false;
            bool verbatim = false;
            bool escaped = false;
            for (int index = open; index < source.Length; index++)
            {
                char current = source[index];
                if (inString)
                {
                    if (verbatim && current == '"' && index + 1 < source.Length && source[index + 1] == '"')
                    {
                        index++;
                        continue;
                    }
                    if (!verbatim && escaped)
                    {
                        escaped = false;
                        continue;
                    }
                    if (!verbatim && current == '\\')
                    {
                        escaped = true;
                        continue;
                    }
                    if (current == '"') inString = false;
                    continue;
                }
                if (current == '"')
                {
                    inString = true;
                    verbatim = index > 0 && source[index - 1] == '@';
                    continue;
                }
                if (current == '{') depth++;
                else if (current == '}' && --depth == 0)
                    return source.Substring(open, index - open + 1);
            }
            return null;
        }

        private static RecordSpec[] BuildRecords()
        {
            Type stringList = typeof(List<string>);
            Assembly assembly = typeof(InventorySnapshotV2WireProtocolVocabulary).Assembly;
            Type wgoEntryType = ResolveType(assembly, WgoEntryTypeName);
            Type dropEntryType = ResolveType(assembly, DropEntryTypeName);
            Type wgoList = wgoEntryType == null
                ? null
                : typeof(List<>).MakeGenericType(wgoEntryType);
            Type dropList = dropEntryType == null
                ? null
                : typeof(List<>).MakeGenericType(dropEntryType);
            return new[]
            {
                new RecordSpec(StateFieldManifest.InventorySnapshotPayloadId, SnapshotTypeName,
                    F("Version", typeof(byte), StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                        StateFieldDisposition.ConsumeAsFraming, true, "Version = PayloadVersion", "writer.Write(snapshot.Version);"),
                    F("OriginSteamId", typeof(ulong), StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                        StateFieldDisposition.ConsumeAsFraming, true, "OriginSteamId = GetLocalSteamId()", "writer.Write(snapshot.OriginSteamId);"),
                    F("Sequence", typeof(uint), StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                        StateFieldDisposition.ConsumeAsFraming, true, "snapshot.Sequence = reservedSequence", "writer.Write(snapshot.Sequence);",
                        captureFile: SendFile),
                    F("IsFull", typeof(bool), StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                        StateFieldDisposition.ConsumeAsFraming, true, "IsFull = fullSnapshot", "writer.Write(snapshot.IsFull ? (byte)1 : (byte)0);"),
                    F("HasToolbar", typeof(bool), StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                        StateFieldDisposition.ConsumeAsFraming, true, "snapshot.HasToolbar = false", "writer.Write(snapshot.HasToolbar ? (byte)1 : (byte)0);"),
                    F("HasDrops", typeof(bool), StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                        StateFieldDisposition.ConsumeAsFraming, true, "snapshot.HasDrops =", "writer.Write(snapshot.HasDrops ? (byte)1 : (byte)0);"),
                    F("HasChanges", typeof(bool), StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        StateFieldDisposition.RecomputeLocally, false, "snapshot.HasChanges =", ""),
                    F("ToolbarItems", stringList, StateOwnershipKind.Character, StateFieldLane.CharacterRecord,
                        StateFieldDisposition.ReadOnlySource, true, "ToolbarItems = new List<string>()", "WriteText(writer, snapshot.ToolbarItems[i]);", condition: "HasToolbar"),
                    F("WgoEntries", wgoList, StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                        StateFieldDisposition.RecurseIntoChildren, true, "snapshot.WgoEntries.Add(entry)",
                        "WriteWgoEntry(writer, snapshot.WgoEntries[i]);",
                        nestedListElementTypeName: WgoEntryTypeName),
                    F("Drops", dropList, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                        StateFieldDisposition.RecurseIntoChildren, true, "snapshot.Drops = CaptureDrops(isCurrent, captureProof)",
                        "WriteDropEntry(writer, snapshot.Drops[i]);", condition: "HasDrops",
                        nestedListElementTypeName: DropEntryTypeName),
                    F("ToolbarFingerprint", typeof(string), StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        StateFieldDisposition.RecomputeLocally, false, "snapshot.ToolbarFingerprint =", ""),
                    F("DropsFingerprint", typeof(string), StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        StateFieldDisposition.RecomputeLocally, false, "snapshot.DropsFingerprint =", ""),
                    F("Fingerprint", typeof(string), StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        StateFieldDisposition.RecomputeLocally, false, "snapshot.Fingerprint =", ""),
                    F("DiagnosticEligibleWgoCount", typeof(int), StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        StateFieldDisposition.RecomputeLocally, false, "snapshot.DiagnosticEligibleWgoCount =", ""),
                    F("DiagnosticFullEntryCount", typeof(int), StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        StateFieldDisposition.RecomputeLocally, false, "snapshot.DiagnosticFullEntryCount++", ""),
                    F("DiagnosticExplicitDirtyCount", typeof(int), StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        StateFieldDisposition.RecomputeLocally, false, "snapshot.DiagnosticExplicitDirtyCount++", ""),
                    F("DiagnosticMissingBaselineCount", typeof(int), StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        StateFieldDisposition.RecomputeLocally, false, "snapshot.DiagnosticMissingBaselineCount++", ""),
                    F("DiagnosticFingerprintChangedCount", typeof(int), StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        StateFieldDisposition.RecomputeLocally, false, "snapshot.DiagnosticFingerprintChangedCount++", ""),
                    F("DiagnosticDirtyEntries", stringList, StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        StateFieldDisposition.RecomputeLocally, false, "snapshot.DiagnosticDirtyEntries =", ""),
                    F("DiagnosticDropsChange", typeof(string), StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        StateFieldDisposition.RecomputeLocally, false, "snapshot.DiagnosticDropsChange =", "")),
                new RecordSpec(StateFieldManifest.InventoryWgoEntryPayloadId, WgoEntryTypeName,
                    F("Key", typeof(string), StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        StateFieldDisposition.RecomputeLocally, false, "Key = BuildWgoKey(", ""),
                    F("IsLocalPlayerInventory", typeof(bool), StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                        StateFieldDisposition.ConsumeAsFraming, true, "IsLocalPlayerInventory = isLocalPlayerInventory", "writer.Write(entry.IsLocalPlayerInventory ? (byte)1 : (byte)0);"),
                    F("UniqueId", typeof(long), StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                        StateFieldDisposition.ReadOnlySource, true, "UniqueId = wgo.unique_id", "writer.Write(entry.UniqueId);"),
                    F("ObjId", typeof(string), StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                        StateFieldDisposition.ReadOnlySource, true, "ObjId = wgo.obj_id", "WriteText(writer, entry.ObjId);"),
                    F("CustomTag", typeof(string), StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                        StateFieldDisposition.ReadOnlySource, true, "CustomTag = wgo.custom_tag", "WriteText(writer, entry.CustomTag);"),
                    F("Position", null, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                        StateFieldDisposition.ReadOnlySource, true, "Position = ToWireVector3",
                        "WriteVector3(writer, entry.Position);", nestedTypeName: Vector3TypeName),
                    F("ItemJson", typeof(string), StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                        StateFieldDisposition.RecurseIntoChildren, true, "ItemJson = SerializeCampaignChestAwareWgoRoot(", "WriteText(writer, entry.ItemJson);"),
                    F("SecondaryItemJsons", stringList, StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                        StateFieldDisposition.RecurseIntoChildren, true, "SecondaryItemJsons = SerializeCampaignChestAwareWgoSecondary(", "WriteText(writer, entry.SecondaryItemJsons[i]);"),
                    F("Fingerprint", typeof(string), StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        StateFieldDisposition.RecomputeLocally, false, "entry.Fingerprint = BuildCheapWgoFingerprint", "")),
                new RecordSpec(StateFieldManifest.InventoryDropEntryPayloadId, DropEntryTypeName,
                    F("NetId", typeof(string), StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                        StateFieldDisposition.ConsumeAsFraming, true, "NetId = netId", "WriteText(writer, entry.NetId);"),
                    F("ItemJson", typeof(string), StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                        StateFieldDisposition.RecurseIntoChildren, true, "string itemJson = SerializeItem(", "WriteText(writer, entry.ItemJson);"),
                    F("Position", null, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                        StateFieldDisposition.InstallAuthoritative, true, "Position = ToWireVector3",
                        "WriteVector3(writer, entry.Position);", "ApplyDrops(",
                        nestedTypeName: Vector3TypeName),
                    F("ZoneId", typeof(string), StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                        StateFieldDisposition.InstallAuthoritative, true, "ZoneId = drop.zone_id", "WriteText(writer, entry.ZoneId);", "ApplyDrops("),
                    F("Fingerprint", typeof(string), StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                        StateFieldDisposition.RecomputeLocally, false, "entry.Fingerprint = BuildDropFingerprint", ""))
            };
        }

        private static FieldSpec F(string name, Type type, StateOwnershipKind owner, StateFieldLane lane,
            StateFieldDisposition disposition, bool serialized, string capture, string codec,
            string install = "", string condition = "Always", string nestedTypeName = null,
            string nestedListElementTypeName = null, string captureFile = null) =>
            new FieldSpec(name, type, nestedTypeName, nestedListElementTypeName, owner, lane,
                disposition, serialized, capture, codec, install, condition, captureFile);

        private static Dictionary<string, RecordSpec> IndexRecords()
        {
            var result = new Dictionary<string, RecordSpec>(StringComparer.Ordinal);
            foreach (RecordSpec spec in Records)
                result.Add(spec.PayloadId, spec);
            return result;
        }

        private static RecordSpec SpecFor(string payloadId)
        {
            return !string.IsNullOrEmpty(payloadId) && RecordsByPayload.TryGetValue(payloadId, out RecordSpec spec)
                ? spec : null;
        }

        private static RecordSpec SpecFor(Type recordType)
        {
            if (recordType == null ||
                recordType.Assembly != typeof(InventorySnapshotV2WireProtocolVocabulary).Assembly)
                return null;
            if (string.Equals(recordType.FullName, SnapshotTypeName, StringComparison.Ordinal))
                return RecordsByPayload[StateFieldManifest.InventorySnapshotPayloadId];
            if (string.Equals(recordType.FullName, WgoEntryTypeName, StringComparison.Ordinal))
                return RecordsByPayload[StateFieldManifest.InventoryWgoEntryPayloadId];
            if (string.Equals(recordType.FullName, DropEntryTypeName, StringComparison.Ordinal))
                return RecordsByPayload[StateFieldManifest.InventoryDropEntryPayloadId];
            return null;
        }

        private static bool FieldTypeMatches(Type actualType, FieldSpec expected, Assembly recordAssembly)
        {
            if (expected.Type != null)
                return actualType == expected.Type;
            if (actualType == null)
                return false;
            if (expected.NestedTypeName != null)
            {
                return actualType.Assembly == recordAssembly &&
                       string.Equals(actualType.FullName, expected.NestedTypeName,
                           StringComparison.Ordinal);
            }
            if (expected.NestedListElementTypeName != null)
            {
                if (!actualType.IsGenericType ||
                    actualType.GetGenericTypeDefinition() != typeof(List<>))
                    return false;
                Type[] arguments = actualType.GetGenericArguments();
                return arguments.Length == 1 && arguments[0].Assembly == recordAssembly &&
                       string.Equals(arguments[0].FullName,
                           expected.NestedListElementTypeName, StringComparison.Ordinal);
            }
            return false;
        }

        private static Type ResolveType(Assembly assembly, string exactFullName) =>
            assembly?.GetType(exactFullName, throwOnError: false, ignoreCase: false);

        private static bool MatchesExactType(Type type, string exactFullName) =>
            type != null &&
            type.Assembly == typeof(InventorySnapshotV2WireProtocolVocabulary).Assembly &&
            string.Equals(type.FullName, exactFullName, StringComparison.Ordinal);

        private static bool HasField(RecordSpec spec, string name)
        {
            foreach (FieldSpec field in spec.Fields)
                if (string.Equals(field.Name, name, StringComparison.Ordinal)) return true;
            return false;
        }

        private static string PayloadForTypeName(Type type) =>
            type?.FullName == SnapshotTypeName ? StateFieldManifest.InventorySnapshotPayloadId :
            type?.FullName == WgoEntryTypeName ? StateFieldManifest.InventoryWgoEntryPayloadId :
            type?.FullName == DropEntryTypeName ? StateFieldManifest.InventoryDropEntryPayloadId :
            StateFieldManifest.InventorySnapshotPayloadId;

        private static StateFieldDiagnostic Diagnostic(string payload, string field, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                payload, field ?? string.Empty, message);
    }
}
