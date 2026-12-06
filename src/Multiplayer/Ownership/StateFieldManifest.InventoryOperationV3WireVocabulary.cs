using System;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    /// <summary>
    /// Independent field, CLR-shape and contextual ownership vocabulary for
    /// InventorySync v3. The request/checkpoint values are admitted operation
    /// inputs, not canonical state; only an authenticated host result may
    /// publish the optional campaign WGO entry.
    /// </summary>
    internal static class InventoryOperationV3WireProtocolVocabulary
    {
        private const BindingFlags DeclaredInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags AllInstance = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic;
        private const string CodecFile = "Multiplayer/Gameplay/InventoryOperationV3Codec.cs";
        private const string ManagerFile = "Multiplayer/Gameplay/InventorySync.cs";
        private const string ProducerFile = "Multiplayer/Gameplay/InventorySync.OperationV3LocalProducers.cs";
        private const string ReceiveFile = "Multiplayer/Gameplay/InventorySync.OperationV3.cs";
        private const string LifetimeFile = "Multiplayer/Gameplay/InventorySync.OperationV3Lifetime.cs";
        private const string HandlerFile = "Multiplayer/Gameplay/InventorySync.OperationV3Handlers.cs";
        private const string PersonalHandlerFile = "Multiplayer/Gameplay/InventorySync.OperationV3PersonalHandlers.cs";
        private const string PersonalContinuationsFile = "Multiplayer/Gameplay/InventorySync.OperationV3PersonalContinuations.cs";
        private const string PersonalTreeFile = "Multiplayer/Gameplay/InventorySync.PersonalCheckpointTree.cs";
        private const string CampaignChestTreesFile = "Multiplayer/Gameplay/InventorySync.CampaignChestItemTrees.cs";
        private const string NestedItemCodecFile = "Multiplayer/Ownership/BoundedNestedSecondaryItemJson.cs";
        private const string FloorChestsFile = "Multiplayer/Gameplay/InventorySync.OperationV3FloorChests.cs";
        private const string CodecPrefix = "GraveyardKeeperCoop.Multiplayer.InventoryOperationV3Codec+";
        private const string VectorTypeName =
            "GraveyardKeeperCoop.Multiplayer.InventorySnapshotV2Codec+Vector3Value";
        private static readonly object VectorShapeSync = new object();
        private static readonly Dictionary<Type, bool> VectorShapeVerdicts =
            new Dictionary<Type, bool>();

        private sealed class FieldSpec
        {
            internal FieldSpec(string name, string clrType, StateOwnershipKind owner,
                StateFieldLane lane, StateFieldDisposition disposition,
                string capture, string codec, string install, string condition = "Always",
                string captureFile = ManagerFile)
            {
                Name = name;
                ClrType = clrType;
                Owner = owner;
                Lane = lane;
                Disposition = disposition;
                Capture = capture;
                Codec = codec;
                Install = install;
                Condition = condition;
                CaptureFile = captureFile;
            }
            internal string Name { get; }
            internal string ClrType { get; }
            internal StateOwnershipKind Owner { get; }
            internal StateFieldLane Lane { get; }
            internal StateFieldDisposition Disposition { get; }
            internal string Capture { get; }
            internal string Codec { get; }
            internal string Install { get; }
            internal string Condition { get; }
            internal string CaptureFile { get; }
        }

        private sealed class RecordSpec
        {
            internal RecordSpec(string payloadId, string typeName,
                string captureFile, string installFile, params FieldSpec[] fields)
            {
                PayloadId = payloadId;
                TypeName = typeName;
                CaptureFile = captureFile;
                InstallFile = installFile;
                Fields = fields;
            }
            internal string PayloadId { get; }
            internal string TypeName { get; }
            internal string CaptureFile { get; }
            internal string InstallFile { get; }
            internal FieldSpec[] Fields { get; }
        }

        private static readonly string HeaderCaptureFile = CodecFile;
        private static readonly RecordSpec[] Records = BuildRecords();

        internal static bool IsPayload(string payloadId) => Find(payloadId) != null;

        internal static bool IsField(string payloadId, string fieldName)
        {
            RecordSpec spec = Find(payloadId);
            if (spec == null || fieldName == null) return false;
            for (int i = 0; i < spec.Fields.Length; i++)
                if (string.Equals(spec.Fields[i].Name, fieldName, StringComparison.Ordinal))
                    return true;
            return false;
        }

        internal static bool IsExactOperationField(string payloadId, string fieldName) =>
            IsField(payloadId, fieldName);

        internal static bool EnsureAllCoverage(params Type[] types)
        {
            // One type per record in declaration order, then the vector value type.
            if (types == null || types.Length != Records.Length + 1) return false;
            Assembly assembly = typeof(InventoryOperationV3WireProtocolVocabulary).Assembly;
            for (int i = 0; i < Records.Length; i++)
            {
                Type type = types[i];
                if (!MatchesExactType(type, Records[i].TypeName) ||
                    type.Assembly != assembly ||
                    !StateFieldRecordGuard.EnsureCoverage(Records[i].PayloadId, type))
                    return false;
            }
            Type vector = types[Records.Length];
            return string.Equals(vector?.FullName, VectorTypeName, StringComparison.Ordinal) &&
                vector.Assembly == assembly &&
                IsVectorShapeValid(vector);
        }

        private static bool IsVectorShapeValid(Type vector)
        {
            lock (VectorShapeSync)
                if (VectorShapeVerdicts.TryGetValue(vector, out bool valid))
                    return valid;

            bool shapeValid =
                InventorySnapshotV2WireProtocolVocabulary.ValidateVector3Type(vector).Length == 0;
            lock (VectorShapeSync)
                VectorShapeVerdicts[vector] = shapeValid;
            return shapeValid;
        }

        internal static string[] GetExpectedPhysicalFields(Type recordType)
        {
            RecordSpec spec = SpecFor(recordType);
            if (spec == null) return Array.Empty<string>();
            var result = new string[spec.Fields.Length];
            for (int i = 0; i < result.Length; i++) result[i] = spec.Fields[i].Name;
            Array.Sort(result, StringComparer.Ordinal);
            return result;
        }

        internal static StateFieldDiagnostic[] ValidateRecordType(Type recordType)
        {
            RecordSpec spec = SpecFor(recordType);
            if (spec == null)
                return new[] { Diagnostic(string.Empty, recordType?.FullName ?? string.Empty,
                    "runtime type is outside the exact InventorySync v3 payload set") };

            var diagnostics = new List<StateFieldDiagnostic>();
            if (!recordType.IsClass || !recordType.IsNestedAssembly || !recordType.IsSealed ||
                recordType.IsAbstract || recordType.BaseType != typeof(object) ||
                recordType.Assembly != typeof(InventoryOperationV3WireProtocolVocabulary).Assembly)
                diagnostics.Add(Diagnostic(spec.PayloadId, recordType.Name,
                    "runtime type is not the exact internal sealed InventorySync v3 record"));

            var actual = new Dictionary<string, FieldInfo>(StringComparer.Ordinal);
            foreach (FieldInfo field in recordType.GetFields(DeclaredInstance))
                if (actual.ContainsKey(field.Name))
                    diagnostics.Add(Diagnostic(spec.PayloadId, field.Name,
                        "InventorySync v3 record declares a duplicate physical field"));
                else actual.Add(field.Name, field);
            if (actual.Count != spec.Fields.Length)
                diagnostics.Add(Diagnostic(spec.PayloadId, recordType.Name,
                    "InventorySync v3 physical field count differs from its independent schema"));

            foreach (FieldSpec expected in spec.Fields)
            {
                if (!actual.TryGetValue(expected.Name, out FieldInfo field))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RuleWithoutMember,
                        spec.PayloadId, expected.Name, "required InventorySync v3 field is missing"));
                    continue;
                }
                if (!field.IsPublic || field.IsStatic || field.IsInitOnly || field.IsLiteral ||
                    !MatchesFieldType(field.FieldType, expected.ClrType, recordType.Assembly))
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.RecordMemberTypeMismatch,
                        spec.PayloadId, expected.Name,
                        "InventorySync v3 field visibility, mutability or exact CLR type changed"));
            }
            foreach (KeyValuePair<string, FieldInfo> field in actual)
                if (!HasField(spec, field.Key))
                    diagnostics.Add(Diagnostic(spec.PayloadId, field.Key,
                        "physical field is outside the independent InventorySync v3 schema"));
            if (recordType.GetProperties(AllInstance).Length != 0)
                diagnostics.Add(Diagnostic(spec.PayloadId, recordType.Name,
                    "InventorySync v3 records use fields only"));
            foreach (MethodInfo method in recordType.GetMethods(DeclaredInstance))
                if (!method.IsSpecialName)
                    diagnostics.Add(Diagnostic(spec.PayloadId, method.Name,
                        "InventorySync v3 record declares an unclassified instance method"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateManifest(
            string payloadId, IList<StateFieldRule> rules)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            RecordSpec spec = Find(payloadId);
            if (spec == null) return diagnostics.ToArray();
            var actual = new Dictionary<string, StateFieldRule>(StringComparer.Ordinal);
            if (rules != null)
            {
                for (int i = 0; i < rules.Count; i++)
                {
                    StateFieldRule rule = rules[i];
                    if (rule == null || string.IsNullOrEmpty(rule.FieldName)) continue;
                    if (actual.ContainsKey(rule.FieldName))
                        diagnostics.Add(Diagnostic(payloadId, rule.FieldName,
                            "InventorySync v3 logical member is classified more than once"));
                    else actual.Add(rule.FieldName, rule);
                }
            }

            foreach (FieldSpec expected in spec.Fields)
            {
                if (!actual.TryGetValue(expected.Name, out StateFieldRule rule))
                {
                    diagnostics.Add(new StateFieldDiagnostic(StateFieldDiagnosticCode.MemberWithoutRule,
                        payloadId, expected.Name, "the independent v3 vocabulary requires this logical field"));
                    continue;
                }
                string captureFile = expected.Name == "Version" || expected.Name == "Subtype"
                    ? expected.CaptureFile
                    : spec.CaptureFile;
                string installFile = string.IsNullOrEmpty(expected.Install)
                    ? string.Empty
                    : spec.InstallFile;
                if (rule.Ownership != expected.Owner || rule.Lane != expected.Lane ||
                    rule.Disposition != expected.Disposition || !rule.Serialized ||
                    rule.AnchorKind != StateFieldAnchor.InventoryOperationV3WireField ||
                    !string.Equals(rule.AnchorName, expected.Name, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureToken, expected.Capture, StringComparison.Ordinal) ||
                    !string.Equals(rule.CaptureFile, captureFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecToken, expected.Codec, StringComparison.Ordinal) ||
                    !string.Equals(rule.CodecFile, CodecFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallToken, expected.Install, StringComparison.Ordinal) ||
                    !string.Equals(rule.InstallFile, installFile, StringComparison.Ordinal) ||
                    !string.Equals(rule.SerializationCondition, expected.Condition, StringComparison.Ordinal))
                    diagnostics.Add(Diagnostic(payloadId, expected.Name,
                        "v3 field owner/lane/disposition/condition or capture/codec/use site differs from independent schema"));
                actual.Remove(expected.Name);
            }
            foreach (KeyValuePair<string, StateFieldRule> unexpected in actual)
                diagnostics.Add(Diagnostic(payloadId, unexpected.Key,
                    "logical field is outside the independent InventorySync v3 schema"));
            return diagnostics.ToArray();
        }

        internal static StateFieldDiagnostic[] ValidateSourceEvidence(Func<string, string> readSource)
        {
            var diagnostics = new List<StateFieldDiagnostic>();
            string producers = readSource?.Invoke(ProducerFile);
            string receive = readSource?.Invoke(ReceiveFile);
            string snapshotReceive = readSource?.Invoke(
                "Multiplayer/Gameplay/InventorySync.SnapshotReceive.cs");
            string lifetime = readSource?.Invoke(LifetimeFile);
            string handlers = readSource?.Invoke(HandlerFile);
            string personalHandlers = readSource?.Invoke(PersonalHandlerFile);
            string personalContinuations = readSource?.Invoke(PersonalContinuationsFile);
            string personalTree = readSource?.Invoke(PersonalTreeFile);
            string campaignChestTrees = readSource?.Invoke(CampaignChestTreesFile);
            string nestedItemCodec = readSource?.Invoke(NestedItemCodecFile);
            string vocabulary = readSource?.Invoke(
                "Multiplayer/Ownership/StateFieldManifest.InventoryOperationV3WireVocabulary.cs");
            string manifest = readSource?.Invoke("Multiplayer/Ownership/StateFieldManifest.cs");
            string codec = readSource?.Invoke(CodecFile);
            if (producers == null || receive == null || snapshotReceive == null || lifetime == null ||
                handlers == null || personalHandlers == null ||
                personalContinuations == null || personalTree == null ||
                campaignChestTrees == null || nestedItemCodec == null || vocabulary == null ||
                manifest == null || codec == null)
            {
                diagnostics.Add(Diagnostic(StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId,
                    string.Empty, "InventorySync v3 production source is unavailable"));
                return diagnostics.ToArray();
            }
            RequireBody(receive, "private void HandleChestPayload(CSteamID senderID, byte[] payload)",
                new[] { "InventoryOperationV3ReceiveFlow.TryDispatch(",
                    "CommitOperationV3Lease(lease)", "!IsOperationV3LeasePassiveCurrent(lease)",
                    "HandleChestMoveRequest(senderID,", "HandleChestMoveResult(senderID,",
                    "HandlePersonalUseRequest(senderID,", "HandlePersonalUseDecision(senderID,",
                    "HandlePersonalInventoryCheckpoint(senderID,", "HandlePersonalInventoryCheckpointAck(senderID,",
                    "HandleChestMoveResultAck(senderID,",
                    "HandleFloorChestMoveRequest(senderID,", "HandleFloorChestMoveForward(senderID,",
                    "HandleFloorChestMoveAnswer(senderID,", "HandleFloorChestContentsRelay(senderID,",
                    "EndInventoryOperationV3Lease(lease)" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            RequireBody(snapshotReceive,
                "private InventoryBaselineApplyResult ReceiveInventorySnapshot(",
                new[] { "payload[0] == InventoryOperationV3Codec.Version",
                    "HandleChestPayload(senderID, payload)" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            int v3VersionBranch = snapshotReceive.IndexOf(
                "if (payload[0] == InventoryOperationV3Codec.Version)",
                StringComparison.Ordinal);
            int v3Dispatch = v3VersionBranch < 0 ? -1 : snapshotReceive.IndexOf(
                "HandleChestPayload(senderID, payload)", v3VersionBranch,
                StringComparison.Ordinal);
            int activeV3Prequery = v3VersionBranch < 0 ? -1 : snapshotReceive.IndexOf(
                "CanUseInventoryState()", v3VersionBranch,
                StringComparison.Ordinal);
            if (v3VersionBranch < 0 || v3Dispatch < v3VersionBranch ||
                activeV3Prequery >= v3VersionBranch && activeV3Prequery < v3Dispatch)
                diagnostics.Add(Diagnostic(
                    StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId,
                    "v3 outer dispatch",
                    "the v3 frame must enter lease-guarded dispatch before any active local-state prequery"));
            RequireBody(codec, "internal static bool TryDecode(byte[] payload, out byte subtype, out object record)",
                new[] { "if (!EnsureFieldCoverage()", "reader.ReadByte() != Version",
                    "default:", "stream.Position != stream.Length" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            RequireBody(codec, "internal static bool EnsureFieldCoverage()",
                new[] { "HasValidManifest(",
                    "InventoryOperationV3WireProtocolVocabulary.EnsureAllCoverage(CoverageTypes)" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            RequireBody(manifest, "public static bool HasValidManifest(string payloadId)",
                new[] { "CachedValidation.TryGetValue(", "return cached.Length == 0;",
                    "return Validate(payload).Length == 0;" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            RequireBody(vocabulary, "private static bool IsVectorShapeValid(Type vector)",
                new[] { "VectorShapeVerdicts.TryGetValue(vector, out bool valid)",
                    "ValidateVector3Type(vector)", "VectorShapeVerdicts[vector] = shapeValid" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            RequireBody(codec, "internal static bool TryEncode(ChestMoveRequest request, out byte[] payload)",
                new[] { "if (!EnsureFieldCoverage() || !CanEncode(request))", "TryAddText(ref budget, request.ItemJson)",
                    "writer.Write(request.OperationId);", "writer.Write(request.ExpectedRevision);",
                    "writer.Write(request.UniqueId);", "WriteText(writer, request.ObjId);",
                    "WriteText(writer, request.CustomTag);", "WriteVector3(writer, request.Position);",
                    "WriteText(writer, request.ExpectedToken);", "writer.Write(request.ToChest);",
                    "writer.Write(request.Count);", "WriteText(writer, request.ItemJson);",
                    "TryWrite(request.Version, request.Subtype, budget" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            RequireBody(codec, "internal static bool TryEncode(ChestMoveResult result, out byte[] payload)",
                new[] { "writer.Write(result.TargetSteamId);", "writer.Write(result.OperationId);",
                    "writer.Write(result.Accepted);", "writer.Write(result.Revision);",
                    "WriteText(writer, result.Reason);", "writer.Write(result.HasEntry);",
                    "writer.Write(result.EntryUniqueId);", "WriteText(writer, result.EntryObjId);",
                    "WriteText(writer, result.EntryCustomTag);",
                    "writer.Write(result.EntryIsLocalPlayerInventory);",
                    "WriteVector3(writer, result.EntryPosition);",
                    "WriteText(writer, result.EntryItemJson);",
                    "WriteText(writer, result.EntrySecondaryItemJsons[i]);" },
                StateFieldManifest.InventoryOperationV3ChestMoveResultPayloadId, diagnostics);
            RequireBody(codec, "internal static bool TryEncode(PersonalUseRequest request, out byte[] payload)",
                new[] { "writer.Write(request.OperationId);", "writer.Write(request.CheckpointRevision);",
                    "WriteText(writer, request.ItemId);" },
                StateFieldManifest.InventoryOperationV3PersonalUseRequestPayloadId, diagnostics);
            RequireBody(codec, "internal static bool TryEncode(PersonalUseDecision decision, out byte[] payload)",
                new[] { "writer.Write(decision.OperationId);", "writer.Write(decision.CheckpointRevision);",
                    "writer.Write(decision.Accepted);", "WriteText(writer, decision.Reason);" },
                StateFieldManifest.InventoryOperationV3PersonalUseDecisionPayloadId, diagnostics);
            RequireBody(codec, "internal static bool TryEncode(PersonalInventoryCheckpoint checkpoint, out byte[] payload)",
                new[] { "writer.Write(checkpoint.Revision);", "WriteText(writer, checkpoint.InventoryJson);",
                    "WriteText(writer, checkpoint.SecondaryItemJsons[i]);",
                    "writer.Write((byte)checkpoint.BagAcquisitions.Count);",
                    "WriteText(writer, witness.DropId);", "WriteText(writer, witness.ItemJson);" },
                StateFieldManifest.InventoryOperationV3PersonalCheckpointPayloadId, diagnostics);
            RequireBody(codec, "internal static bool TryEncode(PersonalInventoryCheckpointAck ack, out byte[] payload)",
                new[] { "writer.Write(ack.Revision);", "WriteText(writer, ack.ConfirmedBagAcquisitionDropIds[i]);" },
                StateFieldManifest.InventoryOperationV3PersonalCheckpointAckPayloadId, diagnostics);
            RequireBody(codec, "internal static bool TryEncode(ChestMoveResultAck ack, out byte[] payload)",
                new[] { "writer.Write(ack.OperationId);" },
                StateFieldManifest.InventoryOperationV3ChestMoveResultAckPayloadId, diagnostics);
            RequireBody(codec, "internal static bool TryDispatch(",
                new[] { "!InventoryOperationV3Codec.TryDecode(", "!isDirectionAdmitted(subtype)",
                    "!validateItemTrees(subtype, record)", "!InventoryOperationV3Codec.EnsureFieldCoverage()",
                    "dispatch(subtype, record)" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            RequireBody(lifetime, "private bool TryCaptureInboundOperationV3Lease(",
                new[] { "transport.IsCurrentLobbyMember(sender)",
                    "lobby.IsPeerCompatibilityValidated(sender)",
                    "lobby.HasCompletedHostPeerAdmission(sender)",
                    "online.IsRemotePlayer(sender)",
                    "SteamMatchmaking.GetLobbyOwner(lobby.CurrentLobbyID) == sender",
                    "PeerSupportsPersonalUseValidation(sender)" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            RequireBody(receive, "private static bool TryValidateInventoryOperationV3Items(byte subtype, object record)",
                new[] { "TryValidateCampaignChestOrOrdinaryItemTree(",
                    "ItemOwnershipContext.CampaignWorldState" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            RequireBody(receive, "private static bool TryValidateInventoryOperationV3Items(byte subtype, object record)",
                new[] { "TryValidatePersonalCheckpointInventoryRoot(",
                    "TryValidatePersonalCheckpointItem(",
                    "ref encodedNodes, ref jsonTokens, ref encodedBytes" },
                StateFieldManifest.InventoryOperationV3PersonalCheckpointPayloadId, diagnostics);
            RequireBody(campaignChestTrees, "private static bool TryValidateCampaignChestItemTree(",
                new[] { "BoundedNestedSecondaryItemJson.TryValidateCampaignChestRoot(",
                    "BoundedNestedSecondaryItemJson.TryValidateCampaignChestItem(" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            RequireBody(campaignChestTrees,
                "private static bool TryValidateCampaignChestOrOrdinaryItemTree(\n            string json, bool rootSecondaryCarried,\n            out ItemProducerClaim claim, out string error)",
                new[] { "IsCampaignChestItemTreeDocument(json)",
                    "TryValidateCampaignChestItemTree(", "BoundedItemJson.TryValidate(",
                "ItemOwnershipContext.CampaignWorldState" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            RequireBody(nestedItemCodec,
                "internal static bool TryValidateCampaignChestItemWithBudget(",
                new[] { "ItemOwnershipContext.CampaignWorldState", "ref encodedNodes",
                    "ref jsonTokens", "ref encodedBytes", "CampaignChestLane" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            RequireBody(nestedItemCodec,
                "internal static bool TryValidateCampaignChestRootWithBudget(",
                new[] { "ItemOwnershipContext.CampaignWorldState", "ref encodedNodes",
                    "ref jsonTokens", "ref encodedBytes", "rootSecondaryCarried: true",
                    "CampaignChestLane" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            RequireBody(personalTree, "private static bool TryValidatePersonalCheckpointInventoryRoot(",
                new[] { "TryValidatePersonalCheckpointItem(", "ref encodedNodes",
                    "ref jsonTokens", "ref encodedBytes" },
                StateFieldManifest.InventoryOperationV3PersonalCheckpointPayloadId, diagnostics);
            RequireBody(personalTree, "private static bool TryValidatePersonalCheckpointItem(",
                new[] { "BoundedNestedSecondaryItemJson.TryValidateWithBudget(",
                    "ItemOwnershipContext.SteamIdCharacterState", "ref encodedNodes",
                    "ref jsonTokens", "ref encodedBytes",
                    "BoundedItemJson.TryValidateWithBudget(" },
                StateFieldManifest.InventoryOperationV3PersonalCheckpointPayloadId, diagnostics);
            RequireBody(producers, "internal bool TryBeginChestMove(",
                new[] { "InventoryOperationV3Codec.EnsureFieldCoverage()",
                    "TryEncodeChestMoveRequest(\n                        candidate, operationId, count, toChest, out byte[] preview)",
                    "preview == null", "!TargetCurrent()" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            RequireBody(producers, "internal bool TryDeferPersonalConsumableUse(",
                new[] { "InventoryOperationV3ReceiveFlow.TryRequirePersonalUseSchema(",
                    "return suppressVanilla;" },
                StateFieldManifest.InventoryOperationV3PersonalUseRequestPayloadId, diagnostics);
            RequireBody(receive, "private static bool TryEncodeChestMoveRequest(",
                new[] { "OperationId = operationId", "ExpectedRevision = capture.ExpectedRevision",
                    "UniqueId = capture.ChestUniqueId", "ObjId = capture.ChestObjId",
                    "CustomTag = capture.ChestCustomTag", "Position = capture.ChestPosition",
                    "ExpectedToken = capture.ExpectedToken", "ToChest = toChest",
                    "Count = count", "ItemJson = capture.ItemJson" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            RequireBody(handlers, "private bool BroadcastChestMoveResultCore(",
                new[] { "TargetSteamId = target.m_SteamID", "OperationId = operationId",
                    "Accepted = accepted", "Revision = revision", "Reason = reason",
                    "HasEntry = entry != null", "EntryUniqueId = entry.UniqueId",
                    "EntryObjId = entry.ObjId", "EntryCustomTag = entry.CustomTag",
                    "EntryIsLocalPlayerInventory = entry.IsLocalPlayerInventory",
                    "EntryPosition = entry.Position", "EntryItemJson = entry.ItemJson",
                    "EntrySecondaryItemJsons = entry.SecondaryItemJsons" },
                StateFieldManifest.InventoryOperationV3ChestMoveResultPayloadId, diagnostics);
            RequireBody(personalContinuations, "private void TrySendPendingPersonalUseRequest(",
                new[] { "OperationId = pending.OperationId",
                    "CheckpointRevision = pending.BaselineRevision",
                    "ItemId = pending.ItemId" },
                StateFieldManifest.InventoryOperationV3PersonalUseRequestPayloadId, diagnostics);
            RequireBody(personalHandlers, "private bool SendPersonalUseDecision(",
                new[] { "OperationId = operationId", "CheckpointRevision = checkpointRevision",
                    "Accepted = accepted", "Reason = reason" },
                StateFieldManifest.InventoryOperationV3PersonalUseDecisionPayloadId, diagnostics);
            RequireBody(personalContinuations, "private void TrySendPersonalInventoryCheckpoint(",
                new[] { "Revision = revision", "InventoryJson = inventoryJson",
                    "SecondaryItemJsons = secondaryItems",
                    "BagAcquisitions = CaptureLocalBagAcquisitionWitnesses(" },
                StateFieldManifest.InventoryOperationV3PersonalCheckpointPayloadId, diagnostics);
            RequireBody(personalContinuations, "private List<InventoryOperationV3Codec.PersonalBagAcquisitionWitness>\n            CaptureLocalBagAcquisitionWitnesses(",
                new[] { "DropId = witness.DropId", "RootSecondary = witness.RootSecondary",
                    "RootIndex = witness.RootIndex", "ItemJson = witness.ItemJson" },
                StateFieldManifest.InventoryOperationV3PersonalBagAcquisitionWitnessPayloadId, diagnostics);
            RequireBody(personalHandlers, "private bool SendPersonalInventoryCheckpointAck(",
                new[] { "Revision = revision", "ConfirmedBagAcquisitionDropIds =" },
                StateFieldManifest.InventoryOperationV3PersonalCheckpointAckPayloadId, diagnostics);
            RequireBody(handlers, "private bool SendChestMoveResultAck(",
                new[] { "OperationId = operationId" },
                StateFieldManifest.InventoryOperationV3ChestMoveResultAckPayloadId, diagnostics);
            RequireBody(handlers, "private void HandleChestMoveResultAck(",
                new[] { "ack.OperationId" },
                StateFieldManifest.InventoryOperationV3ChestMoveResultAckPayloadId, diagnostics);
            RequireBody(handlers, "private void HandleChestMoveRequest(",
                new[] { "request.OperationId", "request.ExpectedRevision", "request.UniqueId",
                    "request.ObjId", "request.CustomTag", "request.Position",
                    "request.ExpectedToken", "request.ToChest", "request.Count",
                    "request.ItemJson" },
                StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId, diagnostics);
            RequireBody(handlers, "private void HandleChestMoveResult(",
                new[] { "result.TargetSteamId", "result.OperationId", "result.Accepted",
                    "result.Revision", "result.Reason", "result.HasEntry",
                    "result.EntryUniqueId", "result.EntryObjId", "result.EntryCustomTag",
                    "result.EntryIsLocalPlayerInventory", "result.EntryPosition",
                    "result.EntryItemJson", "result.EntrySecondaryItemJsons" },
                StateFieldManifest.InventoryOperationV3ChestMoveResultPayloadId, diagnostics);
            RequireBody(personalHandlers, "private void HandlePersonalUseRequest(",
                new[] { "request.OperationId", "request.CheckpointRevision", "request.ItemId" },
                StateFieldManifest.InventoryOperationV3PersonalUseRequestPayloadId, diagnostics);
            RequireBody(personalHandlers, "private void HandlePersonalUseDecision(",
                new[] { "decision.OperationId", "decision.CheckpointRevision",
                    "decision.Accepted", "decision.Reason" },
                StateFieldManifest.InventoryOperationV3PersonalUseDecisionPayloadId, diagnostics);
            RequireBody(personalHandlers, "private void HandlePersonalInventoryCheckpoint(",
                new[] { "checkpoint.Revision", "checkpoint.InventoryJson",
                    "checkpoint.SecondaryItemJsons", "checkpoint.BagAcquisitions" },
                StateFieldManifest.InventoryOperationV3PersonalCheckpointPayloadId, diagnostics);
            RequireBody(personalHandlers, "private void HandlePersonalInventoryCheckpointAck(",
                new[] { "ack.Revision", "ack.ConfirmedBagAcquisitionDropIds" },
                StateFieldManifest.InventoryOperationV3PersonalCheckpointAckPayloadId, diagnostics);
            RequireBody(handlers, "private bool TryApplyBagAcquisitionWitnesses(",
                new[] { "witness.DropId", "witness.RootSecondary", "witness.RootIndex",
                    "witness.ItemJson" },
                StateFieldManifest.InventoryOperationV3PersonalBagAcquisitionWitnessPayloadId, diagnostics);
            return diagnostics.ToArray();
        }

        private static void RequireBody(string source, string method, string[] required,
            string payload, List<StateFieldDiagnostic> diagnostics)
        {
            int start = source.IndexOf(method, StringComparison.Ordinal);
            int open = start < 0 ? -1 : source.IndexOf('{', start + method.Length);
            if (open < 0)
            {
                diagnostics.Add(Diagnostic(payload, method,
                    "required v3 source method is missing"));
                return;
            }
            int depth = 0;
            int close = -1;
            for (int i = open; i < source.Length; i++)
            {
                char current = source[i];
                if (current == '/' && i + 1 < source.Length && source[i + 1] == '/')
                {
                    i += 2;
                    while (i < source.Length && source[i] != '\n') i++;
                    continue;
                }
                if (current == '/' && i + 1 < source.Length && source[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < source.Length &&
                           !(source[i] == '*' && source[i + 1] == '/')) i++;
                    i++;
                    continue;
                }
                if (current == '"' || current == '\'')
                {
                    char quote = current;
                    bool verbatim = quote == '"' && i > 0 && source[i - 1] == '@';
                    for (i++; i < source.Length; i++)
                    {
                        if (verbatim && source[i] == '"' && i + 1 < source.Length &&
                            source[i + 1] == '"')
                        {
                            i++;
                            continue;
                        }
                        if (!verbatim && source[i] == '\\')
                        {
                            i++;
                            continue;
                        }
                        if (source[i] == quote) break;
                    }
                    continue;
                }
                if (current == '{') depth++;
                else if (current == '}' && --depth == 0)
                {
                    close = i;
                    break;
                }
            }
            string body = close < 0 ? string.Empty : source.Substring(open, close - open + 1);
            for (int i = 0; i < required.Length; i++)
                if (body.IndexOf(required[i], StringComparison.Ordinal) < 0)
                    diagnostics.Add(Diagnostic(payload, required[i],
                        "required InventorySync v3 operation evidence moved outside its production method"));
        }

        private static bool MatchesFieldType(Type type, string fullName, Assembly assembly)
        {
            if (string.Equals(fullName, VectorTypeName, StringComparison.Ordinal))
                return type != null && type.Assembly == assembly &&
                    string.Equals(type.FullName, VectorTypeName, StringComparison.Ordinal);
            if (string.Equals(fullName, "List<System.String>", StringComparison.Ordinal))
                return type != null && type.IsGenericType &&
                    type.GetGenericTypeDefinition() == typeof(List<>) &&
                    type.GetGenericArguments().Length == 1 &&
                    type.GetGenericArguments()[0] == typeof(string);
            if (string.Equals(
                    fullName,
                    "List<InventoryOperationV3Codec.PersonalBagAcquisitionWitness>",
                    StringComparison.Ordinal))
                return type != null && type.IsGenericType &&
                    type.GetGenericTypeDefinition() == typeof(List<>) &&
                    type.GetGenericArguments().Length == 1 &&
                    string.Equals(
                        type.GetGenericArguments()[0].FullName,
                        CodecPrefix + "PersonalBagAcquisitionWitness",
                        StringComparison.Ordinal);
            return string.Equals(type?.FullName, fullName, StringComparison.Ordinal);
        }

        private static bool MatchesExactType(Type type, string fullName) => type != null &&
            string.Equals(type.FullName, fullName, StringComparison.Ordinal);

        private static bool HasField(RecordSpec spec, string name)
        {
            for (int i = 0; i < spec.Fields.Length; i++)
                if (string.Equals(spec.Fields[i].Name, name, StringComparison.Ordinal)) return true;
            return false;
        }

        private static RecordSpec SpecFor(Type type)
        {
            if (type == null || type.Assembly != typeof(InventoryOperationV3WireProtocolVocabulary).Assembly)
                return null;
            for (int i = 0; i < Records.Length; i++)
                if (string.Equals(type.FullName, Records[i].TypeName, StringComparison.Ordinal))
                    return Records[i];
            return null;
        }

        private static RecordSpec Find(string payloadId)
        {
            for (int i = 0; i < Records.Length; i++)
                if (string.Equals(payloadId, Records[i].PayloadId, StringComparison.Ordinal))
                    return Records[i];
            return null;
        }

        private static FieldSpec F(string name, string type, StateOwnershipKind owner,
            StateFieldLane lane, StateFieldDisposition disposition, string capture,
            string codec, string install, string condition = "Always", string captureFile = ManagerFile) =>
            new FieldSpec(name, type, owner, lane, disposition, capture, codec, install, condition, captureFile);

        private static FieldSpec Header(string name, string subtype, string codec) =>
            F(name, "System.Byte", StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                StateFieldDisposition.ConsumeAsFraming,
                name + " = " + (name == "Version" ? "InventoryOperationV3Codec.Version" : subtype),
                codec, string.Empty, "Always", HeaderCaptureFile);

        private static FieldSpec Argument(string name, string type, StateOwnershipKind owner,
            string capture, string codec, string install, string condition = "Always",
            string captureFile = ManagerFile) =>
            F(name, type, owner, StateFieldLane.AdmittedInventoryOperation,
                StateFieldDisposition.ConsumeAsAdmittedInventoryOperation,
                capture, codec, install, condition, captureFile);

        private static FieldSpec Campaign(string name, string type, StateFieldDisposition disposition,
            string capture, string codec, string install, string condition = "HasEntry") =>
            F(name, type, StateOwnershipKind.Campaign, StateFieldLane.SharedCampaign,
                disposition, capture, codec, install, condition);

        private static FieldSpec CampaignSplit(string name, string type, string capture,
            string codec, string condition = "HasEntry") =>
            F(name, type, StateOwnershipKind.ContextualSplit, StateFieldLane.SharedCampaign,
                StateFieldDisposition.RecurseIntoChildren, capture, codec, string.Empty, condition);

        private static RecordSpec[] BuildRecords()
        {
            return new[]
            {
                new RecordSpec(StateFieldManifest.InventoryOperationV3ChestMoveRequestPayloadId,
                    CodecPrefix + "ChestMoveRequest", ReceiveFile, HandlerFile,
                    Header("Version", "", "writer.Write(version);"),
                    Header("Subtype", "ChestMoveRequestSubtype", "writer.Write(subtype);"),
                    Argument("OperationId", "System.UInt32", StateOwnershipKind.SessionRuntime, "OperationId = operationId", "writer.Write(request.OperationId);", "request.OperationId", captureFile: ReceiveFile),
                    Argument("ExpectedRevision", "System.UInt32", StateOwnershipKind.SessionRuntime, "ExpectedRevision = capture.ExpectedRevision", "writer.Write(request.ExpectedRevision);", "request.ExpectedRevision", captureFile: ReceiveFile),
                    Argument("UniqueId", "System.Int64", StateOwnershipKind.SessionRuntime, "UniqueId = capture.ChestUniqueId", "writer.Write(request.UniqueId);", "request.UniqueId", captureFile: ReceiveFile),
                    Argument("ObjId", "System.String", StateOwnershipKind.SessionRuntime, "ObjId = capture.ChestObjId", "WriteText(writer, request.ObjId);", "request.ObjId", captureFile: ReceiveFile),
                    Argument("CustomTag", "System.String", StateOwnershipKind.SessionRuntime, "CustomTag = capture.ChestCustomTag", "WriteText(writer, request.CustomTag);", "request.CustomTag", captureFile: ReceiveFile),
                    Argument("Position", VectorTypeName, StateOwnershipKind.SessionRuntime, "Position = capture.ChestPosition", "WriteVector3(writer, request.Position);", "request.Position", captureFile: ReceiveFile),
                    Argument("ExpectedToken", "System.String", StateOwnershipKind.SessionRuntime, "ExpectedToken = capture.ExpectedToken", "WriteText(writer, request.ExpectedToken);", "request.ExpectedToken", captureFile: ReceiveFile),
                    Argument("ToChest", "System.Boolean", StateOwnershipKind.SessionRuntime, "ToChest = toChest", "writer.Write(request.ToChest);", "request.ToChest", captureFile: ReceiveFile),
                    Argument("Count", "System.Int32", StateOwnershipKind.SessionRuntime, "Count = count", "writer.Write(request.Count);", "request.Count", captureFile: ReceiveFile),
                    Argument("ItemJson", "System.String", StateOwnershipKind.ContextualSplit, "ItemJson = capture.ItemJson", "WriteText(writer, request.ItemJson);", "request.ItemJson", captureFile: ReceiveFile)),
                new RecordSpec(StateFieldManifest.InventoryOperationV3ChestMoveResultPayloadId,
                    CodecPrefix + "ChestMoveResult", HandlerFile, HandlerFile,
                    Header("Version", "", "writer.Write(version);"),
                    Header("Subtype", "ChestMoveResultSubtype", "writer.Write(subtype);"),
                    Argument("TargetSteamId", "System.UInt64", StateOwnershipKind.SessionRuntime, "TargetSteamId = target.m_SteamID", "writer.Write(result.TargetSteamId);", "result.TargetSteamId"),
                    Argument("OperationId", "System.UInt32", StateOwnershipKind.SessionRuntime, "OperationId = operationId", "writer.Write(result.OperationId);", "result.OperationId"),
                    Argument("Accepted", "System.Boolean", StateOwnershipKind.SessionRuntime, "Accepted = accepted", "writer.Write(result.Accepted);", "result.Accepted"),
                    Argument("Revision", "System.UInt32", StateOwnershipKind.SessionRuntime, "Revision = revision", "writer.Write(result.Revision);", "result.Revision"),
                    Argument("Reason", "System.String", StateOwnershipKind.SessionRuntime, "Reason = reason", "WriteText(writer, result.Reason);", "result.Reason"),
                    Argument("HasEntry", "System.Boolean", StateOwnershipKind.SessionRuntime, "HasEntry = entry != null", "writer.Write(result.HasEntry);", "result.HasEntry"),
                    Campaign("EntryUniqueId", "System.Int64", StateFieldDisposition.ReadOnlySource, "EntryUniqueId = entry.UniqueId", "writer.Write(result.EntryUniqueId);", ""),
                    Campaign("EntryObjId", "System.String", StateFieldDisposition.ReadOnlySource, "EntryObjId = entry.ObjId", "WriteText(writer, result.EntryObjId);", ""),
                    Campaign("EntryCustomTag", "System.String", StateFieldDisposition.ReadOnlySource, "EntryCustomTag = entry.CustomTag", "WriteText(writer, result.EntryCustomTag);", ""),
                    F("EntryIsLocalPlayerInventory", "System.Boolean", StateOwnershipKind.ContextualSplit, StateFieldLane.AdmittedInventoryOperation, StateFieldDisposition.ConsumeAsAdmittedInventoryOperation, "EntryIsLocalPlayerInventory = entry.IsLocalPlayerInventory", "writer.Write(result.EntryIsLocalPlayerInventory);", "result.EntryIsLocalPlayerInventory", "HasEntry"),
                    Campaign("EntryPosition", VectorTypeName, StateFieldDisposition.ReadOnlySource, "EntryPosition = entry.Position", "WriteVector3(writer, result.EntryPosition);", ""),
                    CampaignSplit("EntryItemJson", "System.String", "EntryItemJson = entry.ItemJson", "WriteText(writer, result.EntryItemJson);"),
                    CampaignSplit("EntrySecondaryItemJsons", "List<System.String>", "EntrySecondaryItemJsons = entry.SecondaryItemJsons", "WriteText(writer, result.EntrySecondaryItemJsons[i]);")),
                new RecordSpec(StateFieldManifest.InventoryOperationV3PersonalUseRequestPayloadId,
                    CodecPrefix + "PersonalUseRequest", PersonalContinuationsFile, PersonalHandlerFile,
                    Header("Version", "", "writer.Write(version);"),
                    Header("Subtype", "PersonalUseRequestSubtype", "writer.Write(subtype);"),
                    Argument("OperationId", "System.UInt32", StateOwnershipKind.SessionRuntime, "OperationId = pending.OperationId", "writer.Write(request.OperationId);", "request.OperationId"),
                    Argument("CheckpointRevision", "System.UInt32", StateOwnershipKind.SessionRuntime, "CheckpointRevision = pending.BaselineRevision", "writer.Write(request.CheckpointRevision);", "request.CheckpointRevision"),
                    Argument("ItemId", "System.String", StateOwnershipKind.SessionRuntime, "ItemId = pending.ItemId", "WriteText(writer, request.ItemId);", "request.ItemId")),
                new RecordSpec(StateFieldManifest.InventoryOperationV3PersonalUseDecisionPayloadId,
                    CodecPrefix + "PersonalUseDecision", PersonalHandlerFile, PersonalHandlerFile,
                    Header("Version", "", "writer.Write(version);"),
                    Header("Subtype", "PersonalUseDecisionSubtype", "writer.Write(subtype);"),
                    Argument("OperationId", "System.UInt32", StateOwnershipKind.SessionRuntime, "OperationId = operationId", "writer.Write(decision.OperationId);", "decision.OperationId"),
                    Argument("CheckpointRevision", "System.UInt32", StateOwnershipKind.SessionRuntime, "CheckpointRevision = checkpointRevision", "writer.Write(decision.CheckpointRevision);", "decision.CheckpointRevision"),
                    Argument("Accepted", "System.Boolean", StateOwnershipKind.SessionRuntime, "Accepted = accepted", "writer.Write(decision.Accepted);", "decision.Accepted"),
                    Argument("Reason", "System.String", StateOwnershipKind.SessionRuntime, "Reason = reason", "WriteText(writer, decision.Reason);", "decision.Reason")),
                new RecordSpec(StateFieldManifest.InventoryOperationV3PersonalCheckpointPayloadId,
                    CodecPrefix + "PersonalInventoryCheckpoint", PersonalContinuationsFile, PersonalHandlerFile,
                    Header("Version", "", "writer.Write(version);"),
                    Header("Subtype", "PersonalInventoryCheckpointSubtype", "writer.Write(subtype);"),
                    Argument("Revision", "System.UInt32", StateOwnershipKind.SessionRuntime, "Revision = revision", "writer.Write(checkpoint.Revision);", "checkpoint.Revision"),
                    Argument("InventoryJson", "System.String", StateOwnershipKind.Character, "InventoryJson = inventoryJson", "WriteText(writer, checkpoint.InventoryJson);", "checkpoint.InventoryJson"),
                    Argument("SecondaryItemJsons", "List<System.String>", StateOwnershipKind.Character, "SecondaryItemJsons = secondaryItems", "WriteText(writer, checkpoint.SecondaryItemJsons[i]);", "checkpoint.SecondaryItemJsons"),
                    Argument("BagAcquisitions", "List<InventoryOperationV3Codec.PersonalBagAcquisitionWitness>", StateOwnershipKind.Character, "BagAcquisitions = CaptureLocalBagAcquisitionWitnesses(", "writer.Write((byte)checkpoint.BagAcquisitions.Count);", "checkpoint.BagAcquisitions")),
                new RecordSpec(StateFieldManifest.InventoryOperationV3PersonalBagAcquisitionWitnessPayloadId,
                    CodecPrefix + "PersonalBagAcquisitionWitness", PersonalContinuationsFile, HandlerFile,
                    Argument("DropId", "System.String", StateOwnershipKind.SessionRuntime, "DropId = witness.DropId", "WriteText(writer, witness.DropId);", "witness.DropId"),
                    Argument("RootSecondary", "System.Boolean", StateOwnershipKind.SessionRuntime, "RootSecondary = witness.RootSecondary", "writer.Write(witness.RootSecondary);", "witness.RootSecondary"),
                    Argument("RootIndex", "System.UInt16", StateOwnershipKind.SessionRuntime, "RootIndex = witness.RootIndex", "writer.Write(witness.RootIndex);", "witness.RootIndex"),
                    Argument("ItemJson", "System.String", StateOwnershipKind.Character, "ItemJson = witness.ItemJson", "WriteText(writer, witness.ItemJson);", "witness.ItemJson")),
                new RecordSpec(StateFieldManifest.InventoryOperationV3PersonalCheckpointAckPayloadId,
                    CodecPrefix + "PersonalInventoryCheckpointAck", PersonalHandlerFile, PersonalHandlerFile,
                    Header("Version", "", "writer.Write(version);"),
                    Header("Subtype", "PersonalInventoryCheckpointAckSubtype", "writer.Write(subtype);"),
                    Argument("Revision", "System.UInt32", StateOwnershipKind.SessionRuntime, "Revision = revision", "writer.Write(ack.Revision);", "ack.Revision"),
                    Argument("ConfirmedBagAcquisitionDropIds", "List<System.String>", StateOwnershipKind.SessionRuntime, "ConfirmedBagAcquisitionDropIds =", "WriteText(writer, ack.ConfirmedBagAcquisitionDropIds[i]);", "ack.ConfirmedBagAcquisitionDropIds")),
                new RecordSpec(StateFieldManifest.InventoryOperationV3ChestMoveResultAckPayloadId,
                    CodecPrefix + "ChestMoveResultAck", HandlerFile, HandlerFile,
                    Header("Version", "", "writer.Write(version);"),
                    Header("Subtype", "ChestMoveResultAckSubtype", "writer.Write(subtype);"),
                    Argument("OperationId", "System.UInt32", StateOwnershipKind.SessionRuntime, "OperationId = operationId", "writer.Write(ack.OperationId);", "ack.OperationId")),
                // Floor chest frames (slice d-floor4 part a). Capture is the codec record field; install is the floor handler file.
                new RecordSpec(StateFieldManifest.InventoryOperationV3FloorChestMoveRequestPayloadId,
                    CodecPrefix + "FloorChestMoveRequest", CodecFile, FloorChestsFile,
                    Header("Version", "", "writer.Write(version);"),
                    Header("Subtype", "FloorChestMoveRequestSubtype", "writer.Write(subtype);"),
                    Argument("OperationId", "System.UInt32", StateOwnershipKind.SessionRuntime, "public uint OperationId;", "writer.Write(request.OperationId);", "request.OperationId", captureFile: CodecFile),
                    Argument("ExpectedRevision", "System.UInt32", StateOwnershipKind.SessionRuntime, "public uint ExpectedRevision;", "writer.Write(request.ExpectedRevision);", "request.ExpectedRevision", captureFile: CodecFile),
                    Argument("FloorKey", "System.String", StateOwnershipKind.SessionRuntime, "public string FloorKey = string.Empty;", "WriteText(writer, request.FloorKey);", "request.FloorKey", captureFile: CodecFile),
                    Argument("ExpectedToken", "System.String", StateOwnershipKind.SessionRuntime, "public string ExpectedToken = string.Empty;", "WriteText(writer, request.ExpectedToken);", "request.ExpectedToken", captureFile: CodecFile),
                    Argument("ToChest", "System.Boolean", StateOwnershipKind.SessionRuntime, "public bool ToChest;", "writer.Write(request.ToChest);", "request.ToChest", captureFile: CodecFile),
                    Argument("Count", "System.Int32", StateOwnershipKind.SessionRuntime, "public int Count;", "writer.Write(request.Count);", "request.Count", captureFile: CodecFile),
                    Argument("ItemJson", "System.String", StateOwnershipKind.ContextualSplit, "public string ItemJson = string.Empty;", "WriteText(writer, request.ItemJson);", "request.ItemJson", captureFile: CodecFile)),
                new RecordSpec(StateFieldManifest.InventoryOperationV3FloorChestMoveForwardPayloadId,
                    CodecPrefix + "FloorChestMoveForward", CodecFile, FloorChestsFile,
                    Header("Version", "", "writer.Write(version);"),
                    Header("Subtype", "FloorChestMoveForwardSubtype", "writer.Write(subtype);"),
                    Argument("RequesterSteamId", "System.UInt64", StateOwnershipKind.SessionRuntime, "public ulong RequesterSteamId;", "writer.Write(forward.RequesterSteamId);", "forward.RequesterSteamId", captureFile: CodecFile),
                    Argument("OperationId", "System.UInt32", StateOwnershipKind.SessionRuntime, "public uint OperationId;", "writer.Write(forward.OperationId);", "forward.OperationId", captureFile: CodecFile),
                    Argument("ExpectedRevision", "System.UInt32", StateOwnershipKind.SessionRuntime, "public uint ExpectedRevision;", "writer.Write(forward.ExpectedRevision);", "forward.ExpectedRevision", captureFile: CodecFile),
                    Argument("HolderGeneration", "System.UInt64", StateOwnershipKind.SessionRuntime, "public ulong HolderGeneration;", "writer.Write(forward.HolderGeneration);", "forward.HolderGeneration", captureFile: CodecFile),
                    Argument("FloorKey", "System.String", StateOwnershipKind.SessionRuntime, "public string FloorKey = string.Empty;", "WriteText(writer, forward.FloorKey);", "forward.FloorKey", captureFile: CodecFile),
                    Argument("ExpectedToken", "System.String", StateOwnershipKind.SessionRuntime, "public string ExpectedToken = string.Empty;", "WriteText(writer, forward.ExpectedToken);", "forward.ExpectedToken", captureFile: CodecFile),
                    Argument("ToChest", "System.Boolean", StateOwnershipKind.SessionRuntime, "public bool ToChest;", "writer.Write(forward.ToChest);", "forward.ToChest", captureFile: CodecFile),
                    Argument("Count", "System.Int32", StateOwnershipKind.SessionRuntime, "public int Count;", "writer.Write(forward.Count);", "forward.Count", captureFile: CodecFile),
                    Argument("ItemJson", "System.String", StateOwnershipKind.ContextualSplit, "public string ItemJson = string.Empty;", "WriteText(writer, forward.ItemJson);", "forward.ItemJson", captureFile: CodecFile)),
                new RecordSpec(StateFieldManifest.InventoryOperationV3FloorChestMoveAnswerPayloadId,
                    CodecPrefix + "FloorChestMoveAnswer", CodecFile, FloorChestsFile,
                    Header("Version", "", "writer.Write(version);"),
                    Header("Subtype", "FloorChestMoveAnswerSubtype", "writer.Write(subtype);"),
                    Argument("RequesterSteamId", "System.UInt64", StateOwnershipKind.SessionRuntime, "public ulong RequesterSteamId;", "writer.Write(answer.RequesterSteamId);", "answer.RequesterSteamId", captureFile: CodecFile),
                    Argument("OperationId", "System.UInt32", StateOwnershipKind.SessionRuntime, "public uint OperationId;", "writer.Write(answer.OperationId);", "answer.OperationId", captureFile: CodecFile),
                    Argument("FloorKey", "System.String", StateOwnershipKind.SessionRuntime, "public string FloorKey = string.Empty;", "WriteText(writer, answer.FloorKey);", "answer.FloorKey", captureFile: CodecFile),
                    Argument("Accepted", "System.Boolean", StateOwnershipKind.SessionRuntime, "public bool Accepted;", "writer.Write(answer.Accepted);", "answer.Accepted", captureFile: CodecFile),
                    Argument("Revision", "System.UInt32", StateOwnershipKind.SessionRuntime, "public uint Revision;", "writer.Write(answer.Revision);", "answer.Revision", captureFile: CodecFile),
                    Argument("HolderGeneration", "System.UInt64", StateOwnershipKind.SessionRuntime, "public ulong HolderGeneration;", "writer.Write(answer.HolderGeneration);", "answer.HolderGeneration", captureFile: CodecFile),
                    Argument("Reason", "System.String", StateOwnershipKind.SessionRuntime, "public string Reason = string.Empty;", "WriteText(writer, answer.Reason);", "answer.Reason", captureFile: CodecFile)),
                new RecordSpec(StateFieldManifest.InventoryOperationV3FloorChestContentsRelayPayloadId,
                    CodecPrefix + "FloorChestContentsRelay", CodecFile, FloorChestsFile,
                    Header("Version", "", "writer.Write(version);"),
                    Header("Subtype", "FloorChestContentsRelaySubtype", "writer.Write(subtype);"),
                    Argument("FloorKey", "System.String", StateOwnershipKind.SessionRuntime, "public string FloorKey = string.Empty;", "WriteText(writer, relay.FloorKey);", "relay.FloorKey", captureFile: CodecFile),
                    Argument("Revision", "System.UInt32", StateOwnershipKind.SessionRuntime, "public uint Revision;", "writer.Write(relay.Revision);", "relay.Revision", captureFile: CodecFile),
                    Argument("HolderSteamId", "System.UInt64", StateOwnershipKind.SessionRuntime, "public ulong HolderSteamId;", "writer.Write(relay.HolderSteamId);", "relay.HolderSteamId", captureFile: CodecFile),
                    Argument("HolderGeneration", "System.UInt64", StateOwnershipKind.SessionRuntime, "public ulong HolderGeneration;", "writer.Write(relay.HolderGeneration);", "relay.HolderGeneration", captureFile: CodecFile),
                    Argument("SnapshotSequence", "System.UInt64", StateOwnershipKind.SessionRuntime, "public ulong SnapshotSequence;", "writer.Write(relay.SnapshotSequence);", "relay.SnapshotSequence", captureFile: CodecFile),
                    Argument("ItemJsons", "List<System.String>", StateOwnershipKind.ContextualSplit, "public List<string> ItemJsons = new List<string>();", "WriteText(writer, relay.ItemJsons[i]);", "relay.ItemJsons", captureFile: CodecFile)),
                new RecordSpec(StateFieldManifest.InventoryOperationV3NestedChestDepositRequestPayloadId,
                    CodecPrefix + "NestedChestDepositRequest", ReceiveFile, HandlerFile,
                    Header("Version", "", "writer.Write(version);"),
                    Header("Subtype", "NestedChestDepositRequestSubtype", "writer.Write(subtype);"),
                    Argument("OperationId", "System.UInt32", StateOwnershipKind.SessionRuntime, "OperationId = operationId", "writer.Write(request.OperationId);", "request.OperationId", captureFile: ReceiveFile),
                    Argument("ExpectedRevision", "System.UInt32", StateOwnershipKind.SessionRuntime, "ExpectedRevision = capture.ExpectedRevision", "writer.Write(request.ExpectedRevision);", "request.ExpectedRevision", captureFile: ReceiveFile),
                    Argument("UniqueId", "System.Int64", StateOwnershipKind.SessionRuntime, "UniqueId = capture.ChestUniqueId", "writer.Write(request.UniqueId);", "request.UniqueId", captureFile: ReceiveFile),
                    Argument("ObjId", "System.String", StateOwnershipKind.SessionRuntime, "ObjId = capture.ChestObjId", "WriteText(writer, request.ObjId);", "request.ObjId", captureFile: ReceiveFile),
                    Argument("CustomTag", "System.String", StateOwnershipKind.SessionRuntime, "CustomTag = capture.ChestCustomTag", "WriteText(writer, request.CustomTag);", "request.CustomTag", captureFile: ReceiveFile),
                    Argument("Position", VectorTypeName, StateOwnershipKind.SessionRuntime, "Position = capture.ChestPosition", "WriteVector3(writer, request.Position);", "request.Position", captureFile: ReceiveFile),
                    Argument("ExpectedToken", "System.String", StateOwnershipKind.SessionRuntime, "ExpectedToken = capture.ExpectedToken", "WriteText(writer, request.ExpectedToken);", "request.ExpectedToken", captureFile: ReceiveFile),
                    Argument("ToChest", "System.Boolean", StateOwnershipKind.SessionRuntime, "ToChest = true", "writer.Write(request.ToChest);", "request.ToChest", captureFile: ReceiveFile),
                    Argument("Count", "System.Int32", StateOwnershipKind.SessionRuntime, "Count = count", "writer.Write(request.Count);", "request.Count", captureFile: ReceiveFile),
                    Argument("ItemJson", "System.String", StateOwnershipKind.ContextualSplit, "ItemJson = capture.ItemJson", "WriteText(writer, request.ItemJson);", "request.ItemJson", captureFile: ReceiveFile),
                    Argument("SourceKind", "System.Byte", StateOwnershipKind.SessionRuntime, "SourceKind = capture.NestedPersonalSourceKind", "writer.Write(request.SourceKind);", "witness.SourceKind", captureFile: ReceiveFile),
                    Argument("CheckpointRevision", "System.UInt32", StateOwnershipKind.SessionRuntime, "CheckpointRevision = capture.NestedPersonalCheckpointRevision", "writer.Write(request.CheckpointRevision);", "witness.CheckpointRevision", captureFile: ReceiveFile),
                    Argument("WithdrawalReceiptOperationId", "System.UInt32", StateOwnershipKind.SessionRuntime, "capture.NestedPersonalWithdrawalReceiptOperationId", "writer.Write(request.WithdrawalReceiptOperationId);", "witness.WithdrawalReceiptOperationId", captureFile: ReceiveFile),
                    Argument("RootSecondary", "System.Boolean", StateOwnershipKind.SessionRuntime, "RootSecondary = capture.NestedPersonalRootSecondary", "writer.Write(request.RootSecondary);", "witness.RootSecondary", captureFile: ReceiveFile),
                    Argument("RootIndex", "System.UInt16", StateOwnershipKind.SessionRuntime, "RootIndex = capture.NestedPersonalRootIndex", "writer.Write(request.RootIndex);", "witness.RootIndex", captureFile: ReceiveFile),
                    Argument("PathListKinds", "System.Byte[]", StateOwnershipKind.SessionRuntime, "PathListKinds = (byte[])capture.NestedPersonalPathListKinds.Clone()", "writer.Write(request.PathListKinds[i]);", "witness.PathListKinds", captureFile: ReceiveFile),
                    Argument("PathIndices", "System.UInt16[]", StateOwnershipKind.SessionRuntime, "PathIndices = (ushort[])capture.NestedPersonalPathIndices.Clone()", "writer.Write(request.PathIndices[i]);", "witness.PathIndices", captureFile: ReceiveFile))
            };
        }

        private static StateFieldDiagnostic Diagnostic(string payload, string field, string message) =>
            new StateFieldDiagnostic(StateFieldDiagnosticCode.WireVocabularyMismatch,
                payload, field, message);
    }
}
