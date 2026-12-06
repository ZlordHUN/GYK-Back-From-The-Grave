using System;
using Steamworks;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        private void HandleChestPayload(CSteamID senderID, byte[] payload)
        {
            OperationV3Lease lease = null;
            try
            {
                bool handlerDispatched = false;
                // Which check refused, for the warning below (live 12-06: a joiner's
                // checkpoint was refused three times with no way to tell why).
                string refusedAt = "decode";
                int refusedSubtype = -1;
                bool dispatched = InventoryOperationV3ReceiveFlow.TryDispatch(
                    payload,
                    subtype =>
                    {
                        refusedAt = "direction or session admission";
                        refusedSubtype = subtype;
                        bool admitted = lease == null &&
                            IsInventoryOperationV3DirectionAdmitted(
                                senderID,
                                subtype,
                                out lease);
                        if (admitted) refusedAt = "item check";
                        return admitted;
                    },
                    (subtype, record) =>
                    {
                        bool valid = TryValidateInventoryOperationV3Items(subtype, record);
                        if (valid) refusedAt = "schema or operation lease";
                        return valid;
                    },
                    (subtype, record) =>
                    {
                        if (lease == null || lease.Subtype != subtype ||
                            !CommitOperationV3Lease(lease) ||
                            !IsOperationV3LeasePassiveCurrent(lease))
                            return;

                        handlerDispatched = true;
                        switch (subtype)
                        {
                            case ChestMoveRequest:
                                HandleChestMoveRequest(senderID,
                                    (InventoryOperationV3Codec.ChestMoveRequest)record,
                                    lease);
                                break;
                            case InventoryOperationV3Codec.NestedChestDepositRequestSubtype:
                                HandleNestedChestDepositRequest(senderID,
                                    (InventoryOperationV3Codec.NestedChestDepositRequest)record,
                                    lease);
                                break;
                            case ChestMoveResult:
                                HandleChestMoveResult(senderID,
                                    (InventoryOperationV3Codec.ChestMoveResult)record,
                                    lease);
                                break;
                            case PersonalUseRequest:
                                HandlePersonalUseRequest(senderID,
                                    (InventoryOperationV3Codec.PersonalUseRequest)record,
                                    lease);
                                break;
                            case PersonalUseDecision:
                                HandlePersonalUseDecision(senderID,
                                    (InventoryOperationV3Codec.PersonalUseDecision)record,
                                    lease);
                                break;
                            case PersonalInventoryCheckpoint:
                                HandlePersonalInventoryCheckpoint(senderID,
                                    (InventoryOperationV3Codec.PersonalInventoryCheckpoint)record,
                                    lease);
                                break;
                            case PersonalInventoryCheckpointAck:
                                HandlePersonalInventoryCheckpointAck(senderID,
                                    (InventoryOperationV3Codec.PersonalInventoryCheckpointAck)record,
                                    lease);
                                break;
                            case ChestMoveResultAck:
                                HandleChestMoveResultAck(senderID,
                                    (InventoryOperationV3Codec.ChestMoveResultAck)record,
                                    lease);
                                break;
                            case FloorChestMoveRequest:
                                HandleFloorChestMoveRequest(senderID,
                                    (InventoryOperationV3Codec.FloorChestMoveRequest)record,
                                    lease);
                                break;
                            case FloorChestMoveForward:
                                HandleFloorChestMoveForward(senderID,
                                    (InventoryOperationV3Codec.FloorChestMoveForward)record,
                                    lease);
                                break;
                            case FloorChestMoveAnswer:
                                HandleFloorChestMoveAnswer(senderID,
                                    (InventoryOperationV3Codec.FloorChestMoveAnswer)record,
                                    lease);
                                break;
                            case FloorChestContentsRelay:
                                HandleFloorChestContentsRelay(senderID,
                                    (InventoryOperationV3Codec.FloorChestContentsRelay)record,
                                    lease);
                                break;
                        }
                    });
                if (!dispatched || !handlerDispatched)
                {
                    CoopMod.Logger.LogWarning(
                        "[InventorySync] Refused malformed, unauthorized, or " +
                        "unclassified v3 inventory operation before handler dispatch " +
                        $"(subtype {refusedSubtype}, refused at: {refusedAt})");
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[InventorySync] Failed to process inventory operation: {ex.Message}");
            }
            finally
            {
                EndInventoryOperationV3Lease(lease);
            }
        }

        private bool IsInventoryOperationV3DirectionAdmitted(
            CSteamID senderID,
            byte subtype,
            out OperationV3Lease lease)
        {
            return TryCaptureInboundOperationV3Lease(
                senderID,
                subtype,
                out lease);
        }

        private static bool TryValidateInventoryOperationV3Items(byte subtype, object record)
        {
            if (subtype == ChestMoveRequest &&
                record is InventoryOperationV3Codec.ChestMoveRequest request)
            {
                // The item is only an input to an authenticated operation; this
                // validates the same campaign projection the existing host path
                // materializes, without granting the request canonical authority.
                return TryValidateCampaignChestOrOrdinaryItemTree(
                    request.ItemJson,
                    rootSecondaryCarried: false,
                    out string _);
            }

            if (subtype == InventoryOperationV3Codec.NestedChestDepositRequestSubtype &&
                record is InventoryOperationV3Codec.NestedChestDepositRequest nestedRequest)
            {
                return TryValidateCampaignChestOrOrdinaryItemTree(
                    nestedRequest.ItemJson,
                    rootSecondaryCarried: false,
                    out string _);
            }

            if (subtype == ChestMoveResult &&
                record is InventoryOperationV3Codec.ChestMoveResult result)
            {
                // Legacy local-player rows are deliberately ignored by the
                // result installer and are never materialized as local state.
                if (!result.HasEntry || result.EntryIsLocalPlayerInventory)
                    return true;
                if (!TryValidateCampaignChestOrOrdinaryItemTree(
                        result.EntryItemJson, rootSecondaryCarried: true,
                        out _))
                    return false;
                for (int i = 0; i < result.EntrySecondaryItemJsons.Count; i++)
                    if (!string.IsNullOrEmpty(result.EntrySecondaryItemJsons[i]) &&
                        !TryValidateCampaignChestOrOrdinaryItemTree(
                            result.EntrySecondaryItemJsons[i],
                            rootSecondaryCarried: false, out _))
                        return false;
                return true;
            }

            if (subtype == FloorChestMoveRequest &&
                record is InventoryOperationV3Codec.FloorChestMoveRequest floorRequest)
            {
                return BoundedItemJson.TryValidate(
                    floorRequest.ItemJson,
                    ItemOwnershipContext.CampaignWorldState,
                    out string _);
            }

            if (subtype == FloorChestMoveForward &&
                record is InventoryOperationV3Codec.FloorChestMoveForward floorForward)
            {
                return BoundedItemJson.TryValidate(
                    floorForward.ItemJson,
                    ItemOwnershipContext.CampaignWorldState,
                    out string _);
            }

            if (subtype == FloorChestContentsRelay &&
                record is InventoryOperationV3Codec.FloorChestContentsRelay relay)
            {
                // Each item is one chest slot. A relay that carries an item the campaign projection refuses is
                // dropped before dispatch, so no occupant applies it.
                for (int i = 0; i < relay.ItemJsons.Count; i++)
                    if (!BoundedItemJson.TryValidate(
                            relay.ItemJsons[i],
                            ItemOwnershipContext.CampaignWorldState,
                            out string _))
                        return false;
                return true;
            }

            if (subtype == PersonalInventoryCheckpoint &&
                record is InventoryOperationV3Codec.PersonalInventoryCheckpoint checkpoint)
            {
                if (checkpoint.SecondaryItemJsons == null ||
                    checkpoint.SecondaryItemJsons.Count > MaxPersonalSecondaryItems)
                    return false;
                int encodedNodes = 0;
                int jsonTokens = 0;
                int encodedBytes = 0;
                if (!TryValidatePersonalCheckpointInventoryRoot(
                        checkpoint.InventoryJson,
                        ref encodedNodes, ref jsonTokens, ref encodedBytes,
                        out string _))
                    return false;
                for (int i = 0; i < checkpoint.SecondaryItemJsons.Count; i++)
                    if (!TryValidatePersonalCheckpointItem(
                            checkpoint.SecondaryItemJsons[i],
                            ref encodedNodes, ref jsonTokens, ref encodedBytes,
                            out string _))
                        return false;
                if (checkpoint.BagAcquisitions == null ||
                    checkpoint.BagAcquisitions.Count >
                        InventoryOperationV3Codec.MaxPersonalBagAcquisitionWitnesses)
                    return false;
                for (int i = 0; i < checkpoint.BagAcquisitions.Count; i++)
                {
                    InventoryOperationV3Codec.PersonalBagAcquisitionWitness witness =
                        checkpoint.BagAcquisitions[i];
                    if (witness == null ||
                        !InventoryOperationV3Codec.IsSaneBagAcquisitionDropId(
                            witness.DropId) ||
                        witness.RootIndex >
                            InventoryOperationV3Codec.MaxNestedChestDepositPathIndex ||
                        !TryValidatePersonalCheckpointItem(
                            witness.ItemJson,
                            ref encodedNodes, ref jsonTokens, ref encodedBytes,
                            out string _))
                        return false;
                }
                return true;
            }
            return true;
        }

        private static bool TryValidateInventoryOperationV3SecondaryItem(
            string json, ItemOwnershipContext ownershipContext)
        {
            // The legacy v3 list writer uses an empty string for a null native
            // secondary slot; DeserializeItemList(emptyCreatesDefaultItem:true)
            // restores that placeholder. Preserve it without constructing an
            // Item, while still refusing empty operation/checkpoint roots.
            return string.IsNullOrEmpty(json) ||
                BoundedItemJson.TryValidate(json, ownershipContext, out string _);
        }

        private static bool TryEncodeChestMoveRequest(
            ChestMoveCapture capture,
            uint operationId,
            int count,
            bool toChest,
            out byte[] payload)
        {
            payload = null;
            if (capture?.NestedItemMove == true && toChest)
                return TryEncodeNestedChestDepositRequest(
                    capture, operationId, count, out payload);
            if (capture == null ||
                !TryValidateCampaignChestOrOrdinaryItemTree(
                    capture.ItemJson,
                    rootSecondaryCarried: false,
                    out string _))
                return false;

            return InventoryOperationV3Codec.TryEncode(
                new InventoryOperationV3Codec.ChestMoveRequest
                {
                    OperationId = operationId,
                    ExpectedRevision = capture.ExpectedRevision,
                    UniqueId = capture.ChestUniqueId,
                    ObjId = capture.ChestObjId ?? string.Empty,
                    CustomTag = capture.ChestCustomTag ?? string.Empty,
                    Position = capture.ChestPosition,
                    ExpectedToken = capture.ExpectedToken ?? string.Empty,
                    ToChest = toChest,
                    Count = count,
                    ItemJson = capture.ItemJson ?? string.Empty
                },
                out payload);
        }

        private static bool TryEncodeNestedChestDepositRequest(
            ChestMoveCapture capture,
            uint operationId,
            int count,
            out byte[] payload)
        {
            payload = null;
            if (capture == null || !capture.NestedItemMove ||
                capture.NestedPersonalSourceKind >
                    InventoryOperationV3Codec.NestedChestDepositWithdrawalReceiptSource ||
                capture.NestedPersonalPathListKinds == null ||
                capture.NestedPersonalPathIndices == null ||
                !TryValidateCampaignChestItemTree(
                    capture.ItemJson, rootSecondaryCarried: false,
                    out ItemProducerClaim _, out string _))
                return false;

            return InventoryOperationV3Codec.TryEncode(
                new InventoryOperationV3Codec.NestedChestDepositRequest
                {
                    OperationId = operationId,
                    ExpectedRevision = capture.ExpectedRevision,
                    UniqueId = capture.ChestUniqueId,
                    ObjId = capture.ChestObjId ?? string.Empty,
                    CustomTag = capture.ChestCustomTag ?? string.Empty,
                    Position = capture.ChestPosition,
                    ExpectedToken = capture.ExpectedToken ?? string.Empty,
                    ToChest = true,
                    Count = count,
                    ItemJson = capture.ItemJson ?? string.Empty,
                    SourceKind = capture.NestedPersonalSourceKind,
                    CheckpointRevision = capture.NestedPersonalCheckpointRevision,
                    WithdrawalReceiptOperationId =
                        capture.NestedPersonalWithdrawalReceiptOperationId,
                    RootSecondary = capture.NestedPersonalRootSecondary,
                    RootIndex = capture.NestedPersonalRootIndex,
                    PathListKinds = (byte[])capture.NestedPersonalPathListKinds.Clone(),
                    PathIndices = (ushort[])capture.NestedPersonalPathIndices.Clone()
                },
                out payload);
        }
    }
}
