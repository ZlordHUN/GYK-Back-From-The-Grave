namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    public static partial class StateFieldManifest
    {
        private const string CraftMessageFile = "Multiplayer/Gameplay/CraftMessageCodec.cs";
        private const string CraftEventFile = "Multiplayer/Gameplay/CraftEventCodec.cs";
        private const string CraftEventSinkFile = "Multiplayer/Gameplay/CraftSync.cs";
        private const string CraftSettlementFile = "Multiplayer/Gameplay/CraftSettlementCodec.cs";
        private const string CraftSettlementSinkFile = "Multiplayer/Gameplay/CraftSync.Settlement.cs";
        private const string CraftContainerDeltaFile = "Multiplayer/Gameplay/CraftContainerDeltaCodec.cs";
        private const string CraftContainerDeltaSinkFile = "Multiplayer/Gameplay/CraftSync.ContainerDelta.cs";

        private static PayloadDefinition[] CreateCraftMessageWirePayloads()
        {
            return new[]
            {
                new PayloadDefinition
                {
                    Id = CraftMessagePayloadId,
                    PrimaryFile = CraftMessageFile,
                    CaptureSiteToken = "internal CraftMessage(ulong lobbyId, ulong hostId, ulong epoch, ulong actorId,",
                    CodecSiteToken = "public static bool TryEncode(ulong lobbyId, ulong hostId, ulong epoch, ulong actorId,",
                    MemberTypeName = "CraftMessage",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[] { StateFieldLane.Envelope, StateFieldLane.LocalDerived },
                    BuildRules = BuildCraftMessageRules
                },
                new PayloadDefinition
                {
                    Id = CraftEventPayloadId,
                    PrimaryFile = CraftEventFile,
                    CaptureSiteToken = "internal CraftEvent(uint sequence, byte subtype, uint requestId, ulong targetSteamId,",
                    CodecSiteToken = "public static bool TryDecode(byte[] payload, out CraftEvent result)",
                    MemberTypeName = "CraftEvent",
                    RequiresMemberCoverage = true,
                    RequiresScopedChildSplit = true,
                    RequiredLanes = new[]
                    {
                        StateFieldLane.Envelope,
                        StateFieldLane.AdmittedCraftOperation,
                        StateFieldLane.AdmittedWorkstationProjection
                    },
                    BuildRules = BuildCraftEventRules
                },
                new PayloadDefinition
                {
                    Id = CraftSettlementPayloadId,
                    PrimaryFile = CraftSettlementFile,
                    CaptureSiteToken = "internal CraftSettlement(uint sequence, byte subtype, uint requestId, uint orderId, ulong targetSteamId,",
                    CodecSiteToken = "public static bool TryDecode(byte[] payload, out CraftSettlement result)",
                    MemberTypeName = "CraftSettlement",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[]
                    {
                        StateFieldLane.Envelope,
                        StateFieldLane.AdmittedCraftOperation
                    },
                    BuildRules = BuildCraftSettlementRules
                },
                new PayloadDefinition
                {
                    Id = CraftContainerDeltaPayloadId,
                    PrimaryFile = CraftContainerDeltaFile,
                    CaptureSiteToken = "internal CraftContainerDelta(uint sequence, byte subtype, ulong operationId, ushort iteration, uint leaseRevision,",
                    CodecSiteToken = "public static bool TryDecode(byte[] payload, out CraftContainerDelta result)",
                    MemberTypeName = "CraftContainerDelta",
                    RequiresMemberCoverage = true,
                    RequiredLanes = new[]
                    {
                        StateFieldLane.Envelope,
                        StateFieldLane.AdmittedCraftOperation
                    },
                    BuildRules = BuildCraftContainerDeltaRules
                }
            };
        }

        private static StateFieldRule[] BuildCraftMessageRules()
        {
            return Rules(
                CraftEnvelope("LobbyId", true, "Always",
                    "LobbyId = lobbyId;", "writer.Write(lobbyId);"),
                CraftEnvelope("HostSteamId", true, "Always",
                    "HostSteamId = hostId;", "writer.Write(hostId);"),
                CraftEnvelope("Epoch", true, "Always",
                    "Epoch = epoch;", "writer.Write(epoch);"),
                CraftEnvelope("ActorSteamId", true, "Always",
                    "ActorSteamId = actorId;", "writer.Write(actorId);"),
                CraftDerived("Sequence", "Sequence = sequence;"),
                CraftDerived("Subtype", "Subtype = subtype;"),
                CraftEnvelope("payload", true, "Always",
                    "payload = (byte[])body.Clone();", "writer.Write(frozen);"));
        }

        private static StateFieldRule[] BuildCraftEventRules()
        {
            return Rules(
                CraftEventFraming("Sequence", "Always",
                    "Sequence = sequence;", "uint sequence = reader.ReadUInt32();"),
                CraftEventFraming("Subtype", "Always",
                    "Subtype = subtype;", "byte subtype = reader.ReadByte();"),
                CraftOperation("RequestId", "Subtype == 4 || Subtype == 5",
                    "RequestId = requestId;", "request = reader.ReadUInt32();",
                    "pending.RequestId != requestId"),
                CraftOperation("TargetSteamId", "Subtype == 5",
                    "TargetSteamId = targetSteamId;", "target = reader.ReadUInt64();",
                    "RefuseLegacyLeaseFrame(senderID, \"decision\");"),
                CraftOperation("LeaseRevision", "Subtype == 1 || Subtype == 5",
                    "LeaseRevision = leaseRevision;", "revision = reader.ReadUInt32();",
                    "CraftCompletionAuthority.TryCapture(context, target, uniqueId, senderID.m_SteamID,"),
                CraftOperation("Granted", "Subtype == 5",
                    "Granted = granted;", "granted = CraftSnapshotCodec.ReadBool(reader);",
                    "if (granted && (revision == 0U || revision == uint.MaxValue)) return;"),
                CraftOperation("Reason", "Subtype == 5",
                    "Reason = reason;", "reason = CraftSnapshotCodec.ReadString(reader);",
                    "reason == CraftIdentityExhaustedReason"),
                CraftOperation("CraftId", "Subtype >= 1 && Subtype <= 4",
                    "CraftId = craftId;", "craftId = CraftSnapshotCodec.ReadString(reader);",
                    "balance?.GetDataOrNull<CraftDefinition>(craftId)"),
                CraftOperation("IsWorkContinuation", "Subtype == 2",
                    "IsWorkContinuation = continuation;", "continuation = CraftSnapshotCodec.ReadBool(reader);",
                    "continuation={isWorkContinuation}"),
                CraftOperation("Intent", "Subtype == 4",
                    "Intent = intent;", "intent = reader.ReadByte();",
                    "intent == LeaseIntentCancel"),
                CraftOperation("CheckpointRevision", "Subtype == 2",
                    "CheckpointRevision = checkpointRevision;", "if (subtype == 2 && !ReadClaimTail(reader, continuation, out checkpointRevision, out durabilityIndex, out claimAmount, out operationId, out documents)) return false;",
                    "EvaluatePayerClaim(senderID.m_SteamID, claimedCraft, craft,"),
                CraftOperation("DurabilityIndex", "Subtype == 2",
                    "DurabilityIndex = durabilityIndex;", "if (subtype == 2 && !ReadClaimTail(reader, continuation, out checkpointRevision, out durabilityIndex, out claimAmount, out operationId, out documents)) return false;",
                    "EvaluatePayerClaim(senderID.m_SteamID, claimedCraft, craft,"),
                CraftOperation("ClaimAmount", "Subtype == 2",
                    "ClaimAmount = claimAmount;", "if (subtype == 2 && !ReadClaimTail(reader, continuation, out checkpointRevision, out durabilityIndex, out claimAmount, out operationId, out documents)) return false;",
                    "EvaluatePayerClaim(senderID.m_SteamID, claimedCraft, craft,"),
                CraftOperation("OperationId", "Subtype == 1 || Subtype == 2",
                    "OperationId = operationId;", "if (subtype == 2 && !ReadClaimTail(reader, continuation, out checkpointRevision, out durabilityIndex, out claimAmount, out operationId, out documents)) return false;",
                    "startOperations.Examine(senderID.m_SteamID, claimOperationId, canonicalId, craftId)"),
                // Phase B STORY-03 (B4): the iteration of the operation a completion finishes, settled once per sender and lease.
                CraftOperation("Iteration", "Subtype == 1",
                    "Iteration = iteration;", "iteration = reader.ReadUInt16();",
                    "replay.Contains(completionKey)"),
                CraftOperation("Documents", "Subtype == 2",
                    "Documents = CraftEventCodec.CopyDocuments(documents);", "if (subtype == 2 && !ReadClaimTail(reader, continuation, out checkpointRevision, out durabilityIndex, out claimAmount, out operationId, out documents)) return false;",
                    "EvaluatePayerClaim(senderID.m_SteamID, claimedCraft, craft,"),
                CraftOperation("UniqueId", "Always",
                    "UniqueId = uniqueId;", "uniqueId = reader.ReadInt64();",
                    "remoteCraftAuthority[canonicalId] = senderID.m_SteamID;"),
                CraftOperation("ObjId", "Subtype >= 1 && Subtype <= 4",
                    "ObjId = objId;", "objId = CraftSnapshotCodec.ReadString(reader);", "ObjId = objId,"),
                CraftOperation("CustomTag", "Subtype >= 1 && Subtype <= 4",
                    "CustomTag = customTag;", "tag = CraftSnapshotCodec.ReadString(reader);", "CustomTag = customTag,"),
                CraftOperation("PosX", "Subtype >= 1 && Subtype <= 4",
                    "PosX = x;", "x = CraftSnapshotCodec.ReadFloat(reader);", "PosX = position.x,"),
                CraftOperation("PosY", "Subtype >= 1 && Subtype <= 4",
                    "PosY = y;", "y = CraftSnapshotCodec.ReadFloat(reader);", "PosY = position.y,"),
                CraftOperation("PosZ", "Subtype >= 1 && Subtype <= 4",
                    "PosZ = z;", "z = CraftSnapshotCodec.ReadFloat(reader);", "PosZ = position.z"),
                Rule("finalState", StateOwnershipKind.ContextualSplit,
                    StateFieldLane.AdmittedWorkstationProjection, true,
                    StateFieldDisposition.RecurseIntoChildren, StateFieldAnchor.CraftMessageWireField,
                    "finalState", "this.finalState = finalState == null ? null : CraftSnapshot.CloneEntry(finalState);",
                    "if (CraftSnapshotCodec.ReadBool(reader)) final = CraftSnapshotCodec.ReadEntry(reader);",
                    string.Empty, CraftEventFile, CraftEventFile, string.Empty,
                    "Subtype == 1 && finalStatePresent"));
        }

        // Phase A (A13e): the four settlement frames (subtypes 6 to 9). Each field names where the record takes it,
        // where the strict grammar reads it and where the adapter consumes it; the condition says which subtypes
        // carry it.
        private static StateFieldRule[] BuildCraftSettlementRules()
        {
            return Rules(
                CraftSettlementFraming("Sequence", "Sequence = sequence;", "uint sequence = reader.ReadUInt32();"),
                CraftSettlementFraming("Subtype", "Subtype = subtype;", "byte subtype = reader.ReadByte();"),
                CraftSettlementOperation("RequestId", "Subtype == 6 || Subtype == 9",
                    "RequestId = requestId;", "request = reader.ReadUInt32();",
                    "pending.RequestId != requestId"),
                CraftSettlementOperation("OrderId", "Subtype == 7 || Subtype == 8 || Subtype == 10",
                    "OrderId = orderId;", "order = reader.ReadUInt32();",
                    "settlement.OrderId != orderId"),
                CraftSettlementOperation("TargetSteamId", "Subtype == 7 || Subtype == 9 || Subtype == 10 || Subtype == 11",
                    "TargetSteamId = targetSteamId;", "target = reader.ReadUInt64();",
                    "targetSteamId != context.Session.LocalActorSteamId"),
                CraftSettlementOperation("RequesterSteamId", "Subtype == 7 || Subtype == 10",
                    "RequesterSteamId = requesterSteamId;", "requester = reader.ReadUInt64();",
                    "Requester = requester,"),
                CraftSettlementOperation("UniqueId", "Always",
                    "UniqueId = uniqueId;", "uniqueId = reader.ReadInt64();",
                    "settlements.TryGetValue(uniqueId, out Settlement settlement)"),
                CraftSettlementOperation("ObjId", "Subtype == 6 || Subtype == 7 || Subtype == 10",
                    "ObjId = objId;", "objId = ReadString(reader, MaxStationStringBytes);", "ObjId = objId,"),
                CraftSettlementOperation("CustomTag", "Subtype == 6 || Subtype == 7 || Subtype == 10",
                    "CustomTag = customTag;", "tag = ReadString(reader, MaxStationStringBytes);", "CustomTag = customTag,"),
                CraftSettlementOperation("PosX", "Subtype == 6 || Subtype == 7 || Subtype == 10",
                    "PosX = x;", "x = CraftSnapshotCodec.ReadFloat(reader);", "PosX = position.x,"),
                CraftSettlementOperation("PosY", "Subtype == 6 || Subtype == 7 || Subtype == 10",
                    "PosY = y;", "y = CraftSnapshotCodec.ReadFloat(reader);", "PosY = position.y,"),
                CraftSettlementOperation("PosZ", "Subtype == 6 || Subtype == 7 || Subtype == 10",
                    "PosZ = z;", "z = CraftSnapshotCodec.ReadFloat(reader);", "PosZ = position.z"),
                CraftSettlementOperation("CraftId", "Subtype == 6 || Subtype == 7 || Subtype == 10",
                    "CraftId = craftId;", "craftId = ReadString(reader, MaxRecipeBytes);",
                    "IsCraftingRecipe(craft, recipeId)"),
                CraftSettlementOperation("Amount", "Subtype == 6 || Subtype == 7 || Subtype == 10",
                    "Amount = amount;", "amount = reader.ReadInt32();", "craft.craft_amount != amount"),
                CraftSettlementOperation("LeaseRevision", "Subtype == 7 || Subtype == 8 || Subtype == 9 || Subtype == 10",
                    "LeaseRevision = leaseRevision;", "revision = reader.ReadUInt32();",
                    "settlement.Job.StartLeaseRevision != leaseRevision"),
                CraftSettlementOperation("Flags", "Subtype == 6 || Subtype == 7 || Subtype == 10",
                    "Flags = flags;", "flags = reader.ReadByte();", "Flags = flags,"),
                CraftSettlementOperation("Outcome", "Subtype == 8 || Subtype == 9",
                    "Outcome = outcome;", "outcome = reader.ReadByte();",
                    "outcome == CraftSettlementCodec.VerdictProceed && (revision == 0U"),
                CraftSettlementOperation("Credited", "Subtype == 8",
                    "Credited = credited;", "credited = reader.ReadByte();",
                    "ApplySettleResult(context, settlement, outcome, credited, overflow, refundOpId);"),
                CraftSettlementOperation("Overflow", "Subtype == 8",
                    "Overflow = overflow;", "overflow = reader.ReadByte();",
                    "ApplySettleResult(context, settlement, outcome, credited, overflow, refundOpId);"),
                CraftSettlementOperation("RefundOpId", "Subtype == 8",
                    "RefundOpId = refundOpId;", "refundOpId = reader.ReadUInt64();",
                    "ApplySettleResult(context, settlement, outcome, credited, overflow, refundOpId);"),
                CraftSettlementOperation("Reason", "Subtype == 9",
                    "Reason = reason;", "reason = ReadString(reader, MaxReasonBytes);",
                    "refused: outcome={outcome} reason={reason}"),
                CraftSettlementOperation("OperationId", "Subtype == 6 || Subtype == 7 || Subtype == 8 || Subtype == 10",
                    "OperationId = operationId;", "if (subtype == SubRequest) operationId = reader.ReadUInt64();",
                    "settlement.Job.OperationId != operationId"),
                CraftSettlementOperation("CustodyId", "Subtype == 7 || Subtype == 10 || Subtype == 11",
                    "CustodyId = custodyId;", "if (orderShaped) custody = ReadOrderCustodyId(reader);",
                    "CraftSettlementCodec.WriteOrderCustodyId(bw, settlement.CustodyId);"),
                CraftSettlementOperation("DurabilityIndex", "Subtype == 10",
                    "DurabilityIndex = durabilityIndex;",
                    "ReadRestoreTail(reader, out durabilityIndex, out durabilityCredit, out documents);",
                    "CraftSettlementCodec.TryWriteRestoreTail(bw, record.DurabilityIndex, record.DurabilityCredit, documents);"),
                CraftSettlementOperation("DurabilityCredit", "Subtype == 10",
                    "DurabilityCredit = durabilityCredit;",
                    "ReadRestoreTail(reader, out durabilityIndex, out durabilityCredit, out documents);",
                    "CraftSettlementCodec.TryWriteRestoreTail(bw, record.DurabilityIndex, record.DurabilityCredit, documents);"),
                CraftSettlementOperation("Documents", "Subtype == 10",
                    "Documents = documents;",
                    "ReadRestoreTail(reader, out durabilityIndex, out durabilityCredit, out documents);",
                    "CraftSettlementCodec.TryWriteRestoreTail(bw, record.DurabilityIndex, record.DurabilityCredit, documents);"));
        }

        // Protocol 66: the craft container delta pair (subtypes 12 and 13). Each field names the same capture, reader and
        // effect tokens as CraftMessageWireVocabulary's field specs; the sink is CraftSync.ContainerDelta.cs.
        private static StateFieldRule[] BuildCraftContainerDeltaRules()
        {
            return Rules(
                CraftContainerDeltaFraming("Sequence", "Sequence = sequence;", "uint sequence = reader.ReadUInt32();"),
                CraftContainerDeltaFraming("Subtype", "Subtype = subtype;", "byte subtype = reader.ReadByte();"),
                CraftContainerDeltaOperation("OperationId", "Subtype == 12 || Subtype == 13", "OperationId = operationId;",
                    "ulong operationId = reader.ReadUInt64();", "hostCore.Receive("),
                CraftContainerDeltaOperation("Iteration", "Subtype == 12 || Subtype == 13", "Iteration = iteration;",
                    "ushort iteration = reader.ReadUInt16();", "hostCore.Receive("),
                CraftContainerDeltaOperation("LeaseRevision", "Subtype == 12", "LeaseRevision = leaseRevision;",
                    "revision = reader.ReadUInt32();", "hostCore.Receive("),
                CraftContainerDeltaOperation("CraftId", "Subtype == 12", "CraftId = craftId;",
                    "craftId = ReadBoundedText(reader, MaxRecipeBytes);", "hostCore.Receive("),
                CraftContainerDeltaOperation("UniqueId", "Subtype == 12", "UniqueId = uniqueId;",
                    "uniqueId = reader.ReadInt64();", "hostCore.Receive("),
                CraftContainerDeltaOperation("ObjId", "Subtype == 12", "ObjId = objId;",
                    "objId = ReadBoundedText(reader, MaxTextBytes);", "hostCore.Receive("),
                CraftContainerDeltaOperation("CustomTag", "Subtype == 12", "CustomTag = customTag;",
                    "tag = ReadBoundedText(reader, MaxTextBytes);", "hostCore.Receive("),
                CraftContainerDeltaOperation("PosX", "Subtype == 12", "PosX = x;",
                    "x = CraftSnapshotCodec.ReadFloat(reader);", "hostCore.Receive("),
                CraftContainerDeltaOperation("PosY", "Subtype == 12", "PosY = y;",
                    "y = CraftSnapshotCodec.ReadFloat(reader);", "hostCore.Receive("),
                CraftContainerDeltaOperation("PosZ", "Subtype == 12", "PosZ = z;",
                    "z = CraftSnapshotCodec.ReadFloat(reader);", "hostCore.Receive("),
                CraftContainerDeltaOperation("Kind", "Subtype == 12", "Kind = kind;",
                    "kind = reader.ReadByte();", "hostCore.Receive("),
                CraftContainerDeltaOperation("Entries", "Subtype == 12", "Entries = entries;",
                    "list.Add(ReadEntry(reader));", "hostCore.Receive("),
                CraftContainerDeltaOperation("TargetSteamId", "Subtype == 13", "TargetSteamId = targetSteamId;",
                    "target = reader.ReadUInt64();", "hostCore.Receive("),
                CraftContainerDeltaOperation("Outcome", "Subtype == 13", "Outcome = outcome;",
                    "outcome = reader.ReadByte();", "hostCore.Receive("),
                CraftContainerDeltaOperation("Refusal", "Subtype == 13", "Refusal = refusal;",
                    "refusal = reader.ReadByte();", "hostCore.Receive("));
        }

        private static StateFieldRule CraftContainerDeltaFraming(string name, string capture, string reader)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                true, StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.CraftMessageWireField,
                name, capture, reader, string.Empty, CraftContainerDeltaFile, CraftContainerDeltaFile, string.Empty, "Always");
        }

        private static StateFieldRule CraftContainerDeltaOperation(string name, string condition,
            string capture, string codec, string effect)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedCraftOperation,
                true, StateFieldDisposition.ConsumeAsAdmittedOperation, StateFieldAnchor.CraftMessageWireField,
                name, capture, codec, effect, CraftContainerDeltaFile, CraftContainerDeltaFile, CraftContainerDeltaSinkFile, condition);
        }

        private static StateFieldRule CraftSettlementFraming(string name, string capture, string reader)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                true, StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.CraftMessageWireField,
                name, capture, reader, string.Empty, CraftSettlementFile, CraftSettlementFile, string.Empty, "Always");
        }

        private static StateFieldRule CraftSettlementOperation(string name, string condition,
            string capture, string codec, string effect)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedCraftOperation,
                true, StateFieldDisposition.ConsumeAsAdmittedOperation, StateFieldAnchor.CraftMessageWireField,
                name, capture, codec, effect, CraftSettlementFile, CraftSettlementFile, CraftSettlementSinkFile, condition);
        }

        private static StateFieldRule CraftEnvelope(string name, bool serialized,
            string condition, string capture, string codec)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                serialized, StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.CraftMessageWireField,
                name, capture, codec, string.Empty, CraftMessageFile, CraftMessageFile, string.Empty, condition);
        }

        private static StateFieldRule CraftDerived(string name, string capture)
        {
            return Rule(name, StateOwnershipKind.Derived, StateFieldLane.LocalDerived,
                false, StateFieldDisposition.RecomputeLocally, StateFieldAnchor.CraftMessageWireField,
                name, capture, string.Empty, string.Empty, CraftMessageFile, string.Empty, string.Empty);
        }

        private static StateFieldRule CraftEventFraming(string name, string condition,
            string capture, string reader)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.Envelope,
                true, StateFieldDisposition.ConsumeAsFraming, StateFieldAnchor.CraftMessageWireField,
                name, capture, reader, string.Empty, CraftEventFile, CraftEventFile, string.Empty, condition);
        }

        private static StateFieldRule CraftOperation(string name, string condition,
            string capture, string codec, string effect)
        {
            return Rule(name, StateOwnershipKind.SessionRuntime, StateFieldLane.AdmittedCraftOperation,
                true, StateFieldDisposition.ConsumeAsAdmittedOperation, StateFieldAnchor.CraftMessageWireField,
                name, capture, codec, effect, CraftEventFile, CraftEventFile, CraftEventSinkFile, condition);
        }
    }
}
