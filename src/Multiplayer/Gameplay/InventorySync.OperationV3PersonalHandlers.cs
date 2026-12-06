using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        private sealed class PersonalCheckpointPin
        {
            public RemotePersonalInventoryCheckpoint Value;
            public CharacterHandleContinuation Actor;
            public uint Revision;
            public Item Inventory;
            public List<Item> PrimaryItems;
            public List<Item> SecondaryItems;
            public string InventoryJson;
            public List<string> SecondaryJson;
            public List<string> SecondaryJsonValues;
        }

        private sealed class PersonalReservationPin
        {
            public PersonalUseReservation Value;
            public CharacterHandleContinuation Actor;
            public uint OperationId;
            public string ItemId;
            public int BeforeCount;
            public uint BaselineRevision;
            public float ExpiresAt;
        }

        private sealed class PersonalReceiptPin
        {
            public PersonalUseDecisionReceipt Value;
            public CharacterHandleContinuation Actor;
            public uint OperationId;
            public uint CheckpointRevision;
            public string ItemId;
            public bool Accepted;
            public string Reason;
        }

        private void HandlePersonalInventoryCheckpoint(
            CSteamID senderID,
            InventoryOperationV3Codec.PersonalInventoryCheckpoint checkpoint,
            OperationV3Lease lease)
        {
            if (checkpoint == null ||
                !IsPersonalOperationLeaseCurrent(
                    lease, senderID, PersonalInventoryCheckpoint, localIsHost: true))
                return;

            uint revision = checkpoint.Revision;
            string inventoryJson = checkpoint.InventoryJson ?? string.Empty;
            List<string> secondaryJson = checkpoint.SecondaryItemJsons == null
                ? new List<string>()
                : new List<string>(checkpoint.SecondaryItemJsons);
            CharacterHandleContinuation actor = lease.SenderContinuation;
            ulong actorSteamId = actor.SteamId;

            PersonalCheckpointPin previousPin = PinPersonalCheckpoint(
                remotePersonalInventoryCheckpoints,
                actorSteamId);
            PersonalReservationPin reservationPin = PinPersonalReservation(
                personalUseReservations,
                actorSteamId);
            RemotePersonalInventoryCheckpoint previous =
                previousPin.Value;
            bool previousBelongsToActor = previous != null &&
                SameCharacterContinuation(previousPin.Actor, actor);
            uint currentActorRevision = previousBelongsToActor
                ? previousPin.Revision
                : 0U;

            if (previousBelongsToActor && revision == currentActorRevision)
            {
                if (MatchesPersonalInventoryCheckpoint(
                        previous,
                        inventoryJson,
                        secondaryJson,
                        checkpoint.BagAcquisitions) &&
                    IsPersonalCheckpointHostStateCurrent(
                        lease, senderID, actorSteamId, previousPin, reservationPin))
                {
                    if (!SendPersonalInventoryCheckpointAck(
                            senderID,
                            revision,
                            lease,
                            previous.ConfirmedBagAcquisitionDropIds,
                            () => IsPersonalCheckpointHostStateCurrent(
                                lease, senderID, actorSteamId,
                                previousPin, reservationPin),
                            () => IsPersonalCheckpointResponseRecordCurrent(
                                lease.Session, actor, actorSteamId, previous,
                                revision, new List<string>(
                                    previous.ConfirmedBagAcquisitionDropIds))))
                        return;
                    LogPersonalOperation(
                        lease, senderID, PersonalInventoryCheckpoint, true,
                        () => CoopMod.Logger.LogDebug(
                            $"[InventorySync] Replayed ACK for byte-identical personal " +
                            $"inventory checkpoint revision={revision} from " +
                            $"{senderID.m_SteamID}"));
                }
                else if (IsPersonalCheckpointHostStateCurrent(
                             lease, senderID, actorSteamId, previousPin, reservationPin))
                {
                    LogPersonalOperation(
                        lease, senderID, PersonalInventoryCheckpoint, true,
                        () => CoopMod.Logger.LogWarning(
                            $"[InventorySync] Rejected conflicting duplicate personal " +
                            $"inventory checkpoint revision={revision} from " +
                            $"{senderID.m_SteamID}"));
                }
                return;
            }

            if (previousBelongsToActor && currentActorRevision == uint.MaxValue)
            {
                LogPersonalOperation(
                    lease, senderID, PersonalInventoryCheckpoint, true,
                    () => CoopMod.Logger.LogWarning(
                        $"[InventorySync] Rejected personal inventory checkpoint from " +
                        $"{senderID.m_SteamID}: revision space exhausted"));
                return;
            }

            uint expectedRevision = previousBelongsToActor
                ? currentActorRevision + 1U
                : 1U;
            if (revision != expectedRevision)
            {
                string disposition = revision < expectedRevision
                    ? "stale or duplicate"
                    : "skipped";
                LogPersonalOperation(
                    lease, senderID, PersonalInventoryCheckpoint, true,
                    () => CoopMod.Logger.LogWarning(
                        $"[InventorySync] Rejected {disposition} personal inventory " +
                        $"checkpoint from {senderID.m_SteamID}: received={revision}, " +
                        $"expected={expectedRevision}"));
                return;
            }

            Func<bool> preparationCurrent = () =>
                IsPersonalCheckpointHostStateCurrent(
                    lease, senderID, actorSteamId, previousPin, reservationPin);
            int validatedNodes = 0;
            int validatedTokens = 0;
            int validatedBytes = 0;
            string inventoryError = string.Empty;
            bool documentsValid = secondaryJson.Count <= MaxPersonalSecondaryItems &&
                TryValidatePersonalCheckpointInventoryRoot(
                    inventoryJson, ref validatedNodes, ref validatedTokens,
                    ref validatedBytes, out inventoryError);
            for (int i = 0; documentsValid && i < secondaryJson.Count; i++)
                documentsValid = TryValidatePersonalCheckpointItem(
                    secondaryJson[i], ref validatedNodes, ref validatedTokens,
                    ref validatedBytes, out inventoryError);
            if (!documentsValid || !preparationCurrent())
            {
                LogPersonalOperation(
                    lease, senderID, PersonalInventoryCheckpoint, true,
                    () => CoopMod.Logger.LogWarning(
                        $"[InventorySync] Rejected personal inventory checkpoint " +
                        $"revision={revision} from {senderID.m_SteamID}: " +
                        (string.IsNullOrEmpty(inventoryError)
                            ? "the bounded personal item documents were refused"
                            : inventoryError)));
                return;
            }

            int decodedNodes = 0;
            int decodedTokens = 0;
            int decodedBytes = 0;
            if (!TryDeserializePersonalCheckpointInventoryRootGuarded(
                    inventoryJson, ref decodedNodes, ref decodedTokens,
                    ref decodedBytes, preparationCurrent,
                    out Item decodedInventory, out inventoryError) ||
                decodedInventory == null ||
                !preparationCurrent())
            {
                LogPersonalOperation(
                    lease, senderID, PersonalInventoryCheckpoint, true,
                    () => CoopMod.Logger.LogWarning(
                        $"[InventorySync] Rejected personal inventory checkpoint " +
                        $"revision={revision} from {senderID.m_SteamID}: " +
                        (string.IsNullOrEmpty(inventoryError)
                            ? "receive context changed during item preparation"
                            : inventoryError)));
                return;
            }

            if (!IsPersonalOperationLeaseCurrent(
                    lease, senderID, PersonalInventoryCheckpoint, localIsHost: true) ||
                !IsPersonalCheckpointHostStateCurrent(
                    lease, senderID, actorSteamId, previousPin, reservationPin))
                return;

            // The exact received document and the decoded tree it produced must
            // name the same worker identities. This is the same document/tree
            // evidence the chest and drop receivers check; it catches a
            // decode-time substitution before the shadow is published.
            if (!IsPersonalCheckpointInventoryClaimsCurrent(
                    inventoryJson, decodedInventory))
            {
                LogPersonalOperation(
                    lease, senderID, PersonalInventoryCheckpoint, true,
                    () => CoopMod.Logger.LogWarning(
                        $"[InventorySync] Rejected personal inventory checkpoint " +
                        $"revision={revision} from {senderID.m_SteamID}: the decoded " +
                        "item's worker claim does not match its document"));
                return;
            }

            // Item.inventory_size is backed by native ItemParams.GetInt. Read it
            // only in the staged decode phase, then revalidate every pin before
            // using the captured scalar or publishing any shadow.
            int decodedInventorySize = decodedInventory.inventory_size;
            if (!IsPersonalOperationLeaseCurrent(
                    lease, senderID, PersonalInventoryCheckpoint, localIsHost: true) ||
                !IsPersonalCheckpointHostStateCurrent(
                    lease, senderID, actorSteamId, previousPin, reservationPin))
                return;

            var decodedSecondary = new List<Item>(secondaryJson.Count);
            for (int i = 0; i < secondaryJson.Count; i++)
            {
                if (!TryDeserializePersonalCheckpointItemGuarded(
                        secondaryJson[i],
                        emptyCreatesDefaultItem: true,
                        ref decodedNodes, ref decodedTokens, ref decodedBytes,
                        preparationCurrent,
                        out Item secondaryItem,
                        out string secondaryError) ||
                    secondaryItem == null ||
                    !preparationCurrent())
                {
                    LogPersonalOperation(
                        lease, senderID, PersonalInventoryCheckpoint, true,
                        () => CoopMod.Logger.LogWarning(
                            $"[InventorySync] Rejected personal inventory checkpoint " +
                            $"revision={revision} from {senderID.m_SteamID}: " +
                            (string.IsNullOrEmpty(secondaryError)
                                ? "receive context changed during secondary item preparation"
                                : secondaryError)));
                    return;
                }

                if (!IsPersonalOperationLeaseCurrent(
                        lease, senderID, PersonalInventoryCheckpoint, localIsHost: true) ||
                    !IsPersonalCheckpointHostStateCurrent(
                        lease, senderID, actorSteamId, previousPin, reservationPin))
                    return;

                // An empty secondary slot decodes to the default placeholder;
                // only a non-empty document carries a claim to compare.
                if (!string.IsNullOrEmpty(secondaryJson[i]) &&
                    !IsPersonalCheckpointItemClaimCurrent(secondaryJson[i], secondaryItem))
                {
                    LogPersonalOperation(
                        lease, senderID, PersonalInventoryCheckpoint, true,
                        () => CoopMod.Logger.LogWarning(
                            $"[InventorySync] Rejected personal inventory checkpoint " +
                            $"revision={revision} from {senderID.m_SteamID}: a secondary " +
                            "item's worker claim does not match its document"));
                    return;
                }

                decodedSecondary.Add(secondaryItem);
            }

            // Pin the materialized tree's exact list references before creating
            // the shadow. A later callback must not make validation observe a
            // replacement tree while the published shadow still holds the old
            // list. A null primary list is normalized to the shadow's empty list.
            List<Item> stagedPrimaryItems = decodedInventory.inventory;
            List<Item> shadowPrimaryItems = stagedPrimaryItems ?? new List<Item>();
            List<Item> shadowSecondaryItems = decodedSecondary;
            var validationShadow = new Item
            {
                inventory_size = decodedInventorySize,
                inventory = shadowPrimaryItems,
                secondary_inventory = shadowSecondaryItems
            };
            if (!IsPersonalOperationLeaseCurrent(
                    lease, senderID, PersonalInventoryCheckpoint, localIsHost: true) ||
                !IsPersonalCheckpointHostStateCurrent(
                    lease, senderID, actorSteamId, previousPin, reservationPin))
                return;
            var candidate = new RemotePersonalInventoryCheckpoint
            {
                Actor = actor,
                Session = lease.Session,
                Revision = revision,
                Inventory = validationShadow,
                InventoryJson = inventoryJson,
                SecondaryJson = new List<string>(secondaryJson),
                BagAcquisitions = ClonePersonalBagAcquisitionWitnesses(
                    checkpoint.BagAcquisitions)
            };

            bool removeReservation = false;
            if (reservationPin.Value != null)
            {
                if (!SameCharacterContinuation(reservationPin.Actor, actor))
                {
                    // A new character admission for the same Steam ID may start
                    // a fresh personal baseline. The stale reservation is retired
                    // only in the same callback-free commit as that baseline.
                    removeReservation = true;
                }
                else
                {
                    int currentCount = CountPersonalInventoryItem(
                        validationShadow,
                        reservationPin.ItemId);
                    if (!IsPersonalCheckpointHostStateCurrent(
                            lease, senderID, actorSteamId, previousPin, reservationPin))
                        return;
                    if (reservationPin.BaselineRevision != currentActorRevision ||
                        currentCount >= reservationPin.BeforeCount)
                    {
                        LogPersonalOperation(
                            lease, senderID, PersonalInventoryCheckpoint, true,
                            () => CoopMod.Logger.LogWarning(
                                $"[InventorySync] Rejected personal inventory checkpoint " +
                                $"revision={revision} from {senderID.m_SteamID}: approved " +
                                $"use operation={reservationPin.OperationId} was not " +
                                $"reconciled (baseline={reservationPin.BaselineRevision}, " +
                                $"previous={currentActorRevision}, " +
                                $"item='{reservationPin.ItemId}', " +
                                $"before={reservationPin.BeforeCount}, after={currentCount})"));
                        return;
                    }

                    removeReservation = true;
                }
            }

            if (!IsPersonalOperationLeaseCurrent(
                    lease, senderID, PersonalInventoryCheckpoint, localIsHost: true) ||
                !IsPersonalCheckpointHostStateCurrent(
                    lease, senderID, actorSteamId, previousPin, reservationPin))
                return;

            // Native item getters and the reservation count above can reenter
            // the receiver. Recheck every staged document/tree pair only after
            // those reads are complete, then finish with passive lease and
            // checkpoint pins immediately before publishing the shadow.
            if (!IsPersonalCheckpointItemClaimsCurrent(
                    inventoryJson, decodedInventory, secondaryJson, decodedSecondary))
            {
                LogPersonalOperation(
                    lease, senderID, PersonalInventoryCheckpoint, true,
                    () => CoopMod.Logger.LogWarning(
                        $"[InventorySync] Rejected personal inventory checkpoint " +
                        $"revision={revision} from {senderID.m_SteamID}: a staged " +
                        "item's worker claim no longer matches its document"));
                return;
            }

            // The reservation count and terminal claim reads may reenter and
            // replace the decoded root's primary list. Verify that both the
            // decoded tree and the exact shadow about to be published still
            // refer to the staged lists, including null-to-empty normalization.
            if (!IsPersonalCheckpointShadowListsCurrent(
                    decodedInventory,
                    validationShadow,
                    stagedPrimaryItems,
                    shadowPrimaryItems,
                    shadowSecondaryItems))
            {
                LogPersonalOperation(
                    lease, senderID, PersonalInventoryCheckpoint, true,
                    () => CoopMod.Logger.LogWarning(
                        $"[InventorySync] Rejected personal inventory checkpoint " +
                        $"revision={revision} from {senderID.m_SteamID}: a staged " +
                        "inventory list no longer matches the published shadow"));
                return;
            }

            NestedChestCustodyCheckpointPlan custodyPlan =
                PrepareNestedChestCustodyCheckpoint(
                    lease, actorSteamId, previousPin, candidate);
            if (!IsPersonalOperationLeasePassiveCurrent(
                    lease, senderID, PersonalInventoryCheckpoint, localIsHost: true) ||
                custodyPlan == null ||
                !IsNestedChestCustodyCheckpointPlanCurrent(
                    custodyPlan, lease) ||
                !IsPersonalCheckpointHostStateCurrent(
                    lease, senderID, actorSteamId, previousPin, reservationPin) ||
                custodyPlan.BlockedByReservation)
                return;

            candidate.ConfirmedBagAcquisitionDropIds =
                new List<string>(custodyPlan.ConfirmedBagDropIds);

            // All serializers ran against staged state above. Revalidate the
            // checkpoint, reservation and custody-ledger pins, then publish the
            // checkpoint, ledger rebase and use-reservation retirement in one
            // callback-free block.
            remotePersonalInventoryCheckpoints[actorSteamId] = candidate;
            if (custodyPlan.ReadyToPublish)
                nestedChestCustodyByActor[actorSteamId] = custodyPlan.NextState;
            // The purchased bags this checkpoint credited are committed with its custody state.
            CommitVendorSales(custodyPlan);
            if (removeReservation)
                personalUseReservations.Remove(actorSteamId);

            if (!IsPersonalOperationLeasePassiveCurrent(
                    lease, senderID, PersonalInventoryCheckpoint, localIsHost: true))
                return;
            // Departure custody keeps the exact documents just accepted, so a later
            // departure can keep this member's items. Passive: no callback, no
            // game state, and it stops nothing if it refuses.
            DepartureCustodyRuntime.NoteAcceptedCheckpoint(
                lease.Session,
                candidate.Actor,
                candidate.Revision,
                candidate.InventoryJson,
                candidate.SecondaryJson);
            if (!SendPersonalInventoryCheckpointAck(
                    senderID,
                    revision,
                    lease,
                    candidate.ConfirmedBagAcquisitionDropIds,
                    () => IsPersonalCheckpointCommittedStateCurrent(
                        lease,
                        senderID,
                        actorSteamId,
                        candidate,
                        reservationPin,
                        removeReservation),
                    () => IsPersonalCheckpointResponseRecordCurrent(
                        lease.Session, actor, actorSteamId, candidate,
                        revision, new List<string>(
                            candidate.ConfirmedBagAcquisitionDropIds))))
                return;
            LogPersonalOperation(
                lease, senderID, PersonalInventoryCheckpoint, true,
                () => CoopMod.Logger.LogDebug(
                    $"[InventorySync] Accepted personal inventory checkpoint from " +
                    $"{senderID.m_SteamID}: revision={revision}"));
        }

        private bool SendPersonalInventoryCheckpointAck(
            CSteamID target,
            uint revision,
            OperationV3Lease lease,
            List<string> confirmedBagAcquisitionDropIds,
            Func<bool> isExactStateCurrent,
            Func<bool> messageStateIsCurrent)
        {
            if (isExactStateCurrent == null ||
                target != lease?.Sender ||
                !IsPersonalOperationLeaseCurrent(
                    lease, target, PersonalInventoryCheckpoint, localIsHost: true) ||
                !isExactStateCurrent())
                return false;

            if (!InventoryOperationV3Codec.TryEncode(
                    new InventoryOperationV3Codec.PersonalInventoryCheckpointAck
                    {
                        Revision = revision,
                        ConfirmedBagAcquisitionDropIds =
                            confirmedBagAcquisitionDropIds == null
                                ? new List<string>()
                                : new List<string>(confirmedBagAcquisitionDropIds)
                    },
                    out byte[] payload))
            {
                LogPersonalOperation(
                    lease, target, PersonalInventoryCheckpoint, true,
                    () => CoopMod.Logger.LogWarning(
                        "[InventorySync] Personal checkpoint ACK was not encoded " +
                        "because the bounded v3 schema refused it"));
                return false;
            }

            if (!IsPersonalOperationLeasePassiveCurrent(
                    lease, target, PersonalInventoryCheckpoint, localIsHost: true) ||
                !isExactStateCurrent() ||
                !ReferenceEquals(SteamP2PManager.Instance, lease.Transport))
                return false;

            if (!TryCaptureInventoryResponseDispatchProof(
                    payload, lease.Session, target.m_SteamID,
                    lease.SenderContinuation, messageStateIsCurrent,
                    out Func<bool> dispatchCurrent) ||
                !lease.Transport.TrySendInventorySyncToPeerGuarded(
                    payload, lease.Session, target, isExactStateCurrent,
                    dispatchCurrent))
                return false;
            return IsPersonalOperationLeasePassiveCurrent(
                    lease, target, PersonalInventoryCheckpoint, localIsHost: true) &&
                isExactStateCurrent();
        }

        private void HandlePersonalInventoryCheckpointAck(
            CSteamID senderID,
            InventoryOperationV3Codec.PersonalInventoryCheckpointAck ack,
            OperationV3Lease lease)
        {
            if (ack == null ||
                !IsPersonalOperationLeaseCurrent(
                    lease, senderID, PersonalInventoryCheckpointAck, localIsHost: false))
                return;

            uint revision = ack.Revision;
            CharacterHandleContinuation localActor = lease.LocalContinuation;
            CharacterHandleContinuation recordedActor = personalInventoryActor;
            uint previousAck = lastAcknowledgedPersonalInventoryRevision;
            uint inFlightRevision = personalInventoryCheckpointInFlightRevision;
            byte[] inFlightPayload = personalInventoryCheckpointInFlightPayload;
            LocalOperationAuthority inFlightAuthority =
                personalInventoryCheckpointAuthority;
            List<LocalBagAcquisitionWitness> inFlightBagAcquisitions =
                personalInventoryCheckpointInFlightBagAcquisitions;
            float sentAt = personalInventoryCheckpointSentAt;
            int retryCount = personalInventoryCheckpointRetryCount;
            bool retryExhausted = personalInventoryCheckpointRetryExhausted;
            PendingPersonalUse pending = pendingPersonalUse;
                CharacterActorContext pendingActor = pending?.Actor;
            uint pendingOperationId = pending?.OperationId ?? 0U;
            ulong pendingHost = pending?.HostSteamId ?? 0UL;
            uint pendingBaselineRevision = pending?.BaselineRevision ?? 0U;
            bool pendingRequestSent = pending?.RequestSent ?? false;
            bool pendingDecisionReceived = pending?.DecisionReceived ?? false;
            uint pendingPostUseRevision = pending?.PostUseCheckpointRevision ?? 0U;
            bool pendingInvocationStarted = pending?.VanillaInvocationStarted ?? false;

            var attachedDropIds = new HashSet<string>(StringComparer.Ordinal);
            if (ack.ConfirmedBagAcquisitionDropIds == null ||
                ack.ConfirmedBagAcquisitionDropIds.Count >
                    InventoryOperationV3Codec.MaxPersonalBagAcquisitionWitnesses ||
                inFlightBagAcquisitions == null)
                return;
            foreach (LocalBagAcquisitionWitness bagWitness in inFlightBagAcquisitions)
                if (bagWitness == null ||
                    !ReferenceEquals(bagWitness.Session, lease.Session) ||
                    !SameCharacterContinuation(bagWitness.Actor, localActor) ||
                    !attachedDropIds.Add(bagWitness.DropId))
                    return;
            var confirmedDropIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (string dropId in ack.ConfirmedBagAcquisitionDropIds)
                if (!attachedDropIds.Contains(dropId) || !confirmedDropIds.Add(dropId))
                    return;

            if (inFlightPayload == null ||
                !ReferenceEquals(
                    personalInventoryCheckpointInFlightBagAcquisitions,
                    inFlightBagAcquisitions) ||
                !SameCharacterContinuation(recordedActor, localActor) ||
                revision == 0U || inFlightRevision == 0U ||
                revision != inFlightRevision ||
                revision != (previousAck == uint.MaxValue
                    ? uint.MaxValue
                    : previousAck + 1U) ||
                !IsPersonalCheckpointAckStateCurrent(
                    lease, senderID, localActor, recordedActor,
                    previousAck, inFlightRevision, inFlightPayload,
                    sentAt, retryCount, retryExhausted,
                    pending, pendingActor, pendingOperationId, pendingHost,
                    pendingBaselineRevision, pendingRequestSent,
                    pendingDecisionReceived,
                    pendingPostUseRevision, pendingInvocationStarted) ||
                (inFlightAuthority != null &&
                 !IsLocalOperationAuthorityPassiveCurrent(inFlightAuthority)) ||
                !ReferenceEquals(
                    personalInventoryCheckpointAuthority, inFlightAuthority))
            {
                LogPersonalOperation(
                    lease, senderID, PersonalInventoryCheckpointAck, false,
                    () => CoopMod.Logger.LogWarning(
                        $"[InventorySync] Rejected stale, duplicate, or skipped personal " +
                        $"inventory checkpoint ACK: received={revision}, " +
                        $"in_flight={inFlightRevision}"));
                return;
            }

            if (!IsPersonalOperationLeaseCurrent(
                    lease, senderID, PersonalInventoryCheckpointAck, localIsHost: false) ||
                !ReferenceEquals(
                    personalInventoryCheckpointInFlightBagAcquisitions,
                    inFlightBagAcquisitions) ||
                !IsPersonalCheckpointAckStateCurrent(
                    lease, senderID, localActor, recordedActor,
                    previousAck, inFlightRevision, inFlightPayload,
                    sentAt, retryCount, retryExhausted,
                    pending, pendingActor, pendingOperationId, pendingHost,
                    pendingBaselineRevision, pendingRequestSent,
                    pendingDecisionReceived,
                    pendingPostUseRevision, pendingInvocationStarted) ||
                (inFlightAuthority != null &&
                 !IsLocalOperationAuthorityPassiveCurrent(inFlightAuthority)) ||
                !ReferenceEquals(
                    personalInventoryCheckpointAuthority, inFlightAuthority))
                return;

            float acknowledgedAt = Time.realtimeSinceStartup;
            foreach (LocalBagAcquisitionWitness bagWitness in inFlightBagAcquisitions)
            {
                if (confirmedDropIds.Contains(bagWitness.DropId))
                {
                    if (localBagAcquisitionWitnesses.TryGetValue(
                            bagWitness.DropId, out LocalBagAcquisitionWitness current) &&
                        ReferenceEquals(current, bagWitness))
                        localBagAcquisitionWitnesses.Remove(bagWitness.DropId);
                    continue;
                }

                bagWitness.Reports++;
                if (bagWitness.Reports >= MaxUnconfirmedBagAcquisitionReports)
                    localBagAcquisitionWitnesses.Remove(bagWitness.DropId);
                else
                    bagWitness.NextReportAt =
                        acknowledgedAt + BagAcquisitionReportRetrySeconds;
            }

            personalInventoryLastAcknowledgedPayload = inFlightPayload;
            personalInventoryLastAcknowledgedPrimaryRoots =
                personalInventoryCheckpointInFlightPrimaryRoots;
            personalInventoryLastAcknowledgedSecondaryRoots =
                personalInventoryCheckpointInFlightSecondaryRoots;
            personalInventoryLastAcknowledgedSession = lease.Session;
            personalInventoryLastAcknowledgedActor = localActor;
            personalInventoryLastAcknowledgedRootsRevision = revision;
            lastAcknowledgedPersonalInventoryRevision = revision;
            RetireLocalNestedWithdrawalReceiptsForAcknowledgedCheckpoint(
                lease.Session, localActor);
            personalInventoryCheckpointInFlightRevision = 0U;
            personalInventoryCheckpointInFlightPayload = null;
            personalInventoryCheckpointInFlightPrimaryRoots = null;
            personalInventoryCheckpointInFlightSecondaryRoots = null;
            personalInventoryCheckpointAuthority = null;
            personalInventoryCheckpointInFlightBagAcquisitions =
                new List<LocalBagAcquisitionWitness>();
            personalInventoryCheckpointSentAt = 0f;
            personalInventoryCheckpointRetryCount = 0;
            personalInventoryCheckpointRetryExhausted = false;

            if (!LogPersonalOperation(
                    lease, senderID, PersonalInventoryCheckpointAck, false,
                    () => CoopMod.Logger.LogDebug(
                        $"[InventorySync] Host acknowledged personal inventory " +
                        $"checkpoint revision={revision}")) ||
                !IsPersonalCheckpointAckStateCurrent(
                    lease, senderID, localActor, recordedActor,
                    revision, 0U, null, 0f, 0, false,
                    pending, pendingActor, pendingOperationId, pendingHost,
                    pendingBaselineRevision, pendingRequestSent,
                    pendingDecisionReceived, pendingPostUseRevision,
                    pendingInvocationStarted))
                return;

            bool reconcileUse = pending != null &&
                pendingInvocationStarted && pendingPostUseRevision == revision;
            if (reconcileUse)
            {
                if (!IsPersonalCheckpointAckPendingCurrent(
                        lease, senderID, pending, pendingActor,
                        pendingOperationId, pendingHost,
                        pendingBaselineRevision, pendingRequestSent,
                        pendingDecisionReceived, pendingPostUseRevision,
                        pendingInvocationStarted))
                    return;
                if (!IsCharacterActorContextBoundToLease(
                        pendingActor, pending, lease) ||
                    !IsPersonalCheckpointAckPendingCurrent(
                        lease, senderID, pending, pendingActor,
                        pendingOperationId, pendingHost,
                        pendingBaselineRevision, pendingRequestSent,
                        pendingDecisionReceived, pendingPostUseRevision,
                        pendingInvocationStarted))
                    return;
                ClearPendingPersonalUse(
                    pending,
                    $"post-use checkpoint {revision} acknowledged",
                    lease);
                if (!IsPersonalOperationLeasePassiveCurrent(
                        lease, senderID, PersonalInventoryCheckpointAck, localIsHost: false) ||
                    pendingPersonalUse != null)
                    return;
            }
            else if (!IsPersonalCheckpointAckStateCurrent(
                         lease, senderID, localActor, recordedActor,
                         revision, 0U, null, 0f, 0, false,
                         pending, pendingActor, pendingOperationId, pendingHost,
                         pendingBaselineRevision, pendingRequestSent,
                         pendingDecisionReceived,
                         pendingPostUseRevision, pendingInvocationStarted))
            {
                return;
            }

            TrySendPersonalInventoryCheckpoint(lease);
            if (!IsPersonalOperationLeasePassiveCurrent(
                    lease, senderID, PersonalInventoryCheckpointAck, localIsHost: false))
                return;
            if (reconcileUse)
            {
                if (pendingPersonalUse != null)
                    return;
            }
            else if (!IsPersonalCheckpointAckPendingCurrent(
                         lease, senderID, pending, pendingActor,
                         pendingOperationId, pendingHost,
                         pendingBaselineRevision, pendingRequestSent,
                         pendingDecisionReceived, pendingPostUseRevision,
                         pendingInvocationStarted))
            {
                return;
            }
            TrySendPendingPersonalUseRequest(lease);
            IsPersonalOperationLeasePassiveCurrent(
                lease, senderID, PersonalInventoryCheckpointAck, localIsHost: false);
        }

        private void RetireLocalNestedWithdrawalReceiptsForAcknowledgedCheckpoint(
            ActorOperationSessionBinding session,
            CharacterHandleContinuation actor)
        {
            if (session == null || actor == null ||
                localNestedWithdrawalReceipts.Count == 0)
                return;

            // The host atomically retires standalone withdrawal receipts when
            // it publishes a new accepted checkpoint. Mirror that authority at
            // the matching ACK so later clicks use this exact acknowledged
            // occurrence (or queue a fresh report when it was not included).
            var receipts = new List<KeyValuePair<uint, LocalNestedWithdrawalReceipt>>(
                localNestedWithdrawalReceipts);
            foreach (KeyValuePair<uint, LocalNestedWithdrawalReceipt> entry in receipts)
                if (entry.Value != null &&
                    ReferenceEquals(entry.Value.Session, session) &&
                    SameCharacterContinuation(entry.Value.Actor, actor))
                    localNestedWithdrawalReceipts.Remove(entry.Key);
        }

        private void HandlePersonalUseRequest(
            CSteamID senderID,
            InventoryOperationV3Codec.PersonalUseRequest request,
            OperationV3Lease lease)
        {
            if (request == null ||
                !IsPersonalOperationLeaseCurrent(
                    lease, senderID, PersonalUseRequest, localIsHost: true))
                return;

            uint operationId = request.OperationId;
            uint checkpointRevision = request.CheckpointRevision;
            string itemId = request.ItemId ?? string.Empty;
            CharacterHandleContinuation actor = lease.SenderContinuation;
            ulong actorSteamId = actor.SteamId;
            string receiptKey = PersonalUseDecisionReceiptKey(
                actorSteamId,
                operationId);

            PersonalReceiptPin receiptPin = PinPersonalReceipt(
                personalUseDecisionReceipts,
                receiptKey);
            PersonalReservationPin reservationPin = PinPersonalReservation(
                personalUseReservations,
                actorSteamId);
            PersonalCheckpointPin checkpointPin = PinPersonalCheckpoint(
                remotePersonalInventoryCheckpoints,
                actorSteamId);

            if (receiptPin.Value != null)
            {
                if (!SameCharacterContinuation(receiptPin.Actor, actor))
                {
                    if (!IsPersonalUseRequestStateCurrent(
                            lease, senderID, actorSteamId, receiptKey,
                            receiptPin, reservationPin, checkpointPin))
                        return;
                    SendPersonalUseDecision(
                        senderID, operationId, checkpointRevision, false,
                        "actor admission changed", lease,
                        () => IsPersonalUseRequestStateCurrent(
                            lease, senderID, actorSteamId, receiptKey,
                            receiptPin, reservationPin, checkpointPin));
                    return;
                }

                if (receiptPin.OperationId != operationId ||
                    receiptPin.CheckpointRevision != checkpointRevision ||
                    !string.Equals(receiptPin.ItemId, itemId, StringComparison.Ordinal))
                {
                    if (!IsPersonalUseRequestStateCurrent(
                            lease, senderID, actorSteamId, receiptKey,
                            receiptPin, reservationPin, checkpointPin))
                        return;
                    if (!SendPersonalUseDecision(
                        senderID, operationId, checkpointRevision, false,
                        "operation identity conflict", lease,
                        () => IsPersonalUseRequestStateCurrent(
                            lease, senderID, actorSteamId, receiptKey,
                            receiptPin, reservationPin, checkpointPin)))
                        return;
                    LogPersonalOperation(
                        lease, senderID, PersonalUseRequest, true,
                        () => CoopMod.Logger.LogWarning(
                            $"[InventorySync] Rejected conflicting retry for personal " +
                            $"item use {operationId} from {actorSteamId}"));
                    return;
                }

                if (!IsPersonalUseRequestStateCurrent(
                        lease, senderID, actorSteamId, receiptKey,
                        receiptPin, reservationPin, checkpointPin))
                    return;
                if (!SendPersonalUseDecision(
                        senderID,
                        receiptPin.OperationId,
                        receiptPin.CheckpointRevision,
                        receiptPin.Accepted,
                        receiptPin.Reason,
                        lease,
                        () => IsPersonalUseRequestStateCurrent(
                            lease, senderID, actorSteamId, receiptKey,
                            receiptPin, reservationPin, checkpointPin)))
                    return;
                LogPersonalOperation(
                    lease, senderID, PersonalUseRequest, true,
                    () => CoopMod.Logger.LogDebug(
                        $"[InventorySync] Replayed retained personal item use " +
                        $"decision {operationId} for {actorSteamId}"));
                return;
            }

            // Phase A SAVECUT: admitted, nothing decided or recorded yet. A new request waits while the item hold is on
            // or an earlier held request waits. The retained-receipt answers above, the identity conflict and the
            // actor-admission answers come from a record and stay unheld. A replayed request passes through here once.
            if (!replayingHeldPersonalUse && PersonalUsesWaitNow)
            {
                HoldPersonalUse(lease, senderID, request);
                return;
            }

            if (personalUseDecisionReceipts.Count >= MaxPersonalUseDecisionReceipts ||
                CountPersonalUseDecisionReceipts(actorSteamId) >=
                    MaxPersonalUseDecisionReceiptsPerActor)
            {
                if (!IsPersonalUseRequestStateCurrent(
                        lease, senderID, actorSteamId, receiptKey,
                        receiptPin, reservationPin, checkpointPin))
                    return;
                if (!SendPersonalUseDecision(
                    senderID, operationId, checkpointRevision, false,
                    "personal-use receipt capacity exhausted", lease,
                    () => IsPersonalUseRequestStateCurrent(
                        lease, senderID, actorSteamId, receiptKey,
                        receiptPin, reservationPin, checkpointPin)))
                    return;
                LogPersonalOperation(
                    lease, senderID, PersonalUseRequest, true,
                    () => CoopMod.Logger.LogWarning(
                        "[InventorySync] Refused new personal item use because the " +
                        "session receipt ledger is full"));
                return;
            }

            bool accepted = false;
            string reason = string.Empty;
            bool requiresReservation = false;
            int available = 0;
            float reservationExpiresAt = 0f;
            ItemDefinition definition = null;

            if (operationId == 0U)
                reason = "invalid operation ID";
            else if (string.IsNullOrEmpty(itemId))
                reason = "invalid item";
            else if (checkpointRevision == 0U)
                reason = "invalid personal inventory checkpoint revision";
            else if (reservationPin.Value != null)
            {
                if (!SameCharacterContinuation(reservationPin.Actor, actor))
                {
                    reason = "actor admission changed";
                }
                else
                {
                    float now = Time.realtimeSinceStartup;
                    if (!IsPersonalOperationLeaseCurrent(
                            lease, senderID, PersonalUseRequest, localIsHost: true) ||
                        !IsPersonalUseRequestStateCurrent(
                            lease, senderID, actorSteamId, receiptKey,
                            receiptPin, reservationPin, checkpointPin))
                        return;
                    reason = now < reservationPin.ExpiresAt
                        ? "previous consumable use is still being reconciled"
                        : "previous consumable use was not reconciled";
                }
            }
            else if (checkpointPin.Value == null)
                reason = "personal inventory baseline has not arrived";
            else if (!SameCharacterContinuation(checkpointPin.Actor, actor))
                reason = "personal inventory actor admission changed";
            else if (checkpointPin.Revision != checkpointRevision)
                reason = "personal inventory checkpoint is stale";
            else
            {
                int availableBeforeLookup = CountPersonalInventoryItem(
                    checkpointPin.Inventory,
                    itemId);
                if (!IsPersonalOperationLeaseCurrent(
                        lease, senderID, PersonalUseRequest, localIsHost: true) ||
                    !IsPersonalUseRequestStateCurrent(
                        lease, senderID, actorSteamId, receiptKey,
                        receiptPin, reservationPin, checkpointPin))
                    return;
                try
                {
                    definition = GameBalance.me?.GetDataOrNull<ItemDefinition>(itemId);
                }
                catch
                {
                    definition = null;
                }

                if (!IsPersonalOperationLeaseCurrent(
                        lease, senderID, PersonalUseRequest, localIsHost: true) ||
                    !IsPersonalUseRequestStateCurrent(
                        lease, senderID, actorSteamId, receiptKey,
                        receiptPin, reservationPin, checkpointPin))
                    return;

                bool canBeUsed = definition?.can_be_used == true;
                bool staysOnUse = definition?.stay_on_use == true;
                if (!IsPersonalUseRequestStateCurrent(
                        lease, senderID, actorSteamId, receiptKey,
                        receiptPin, reservationPin, checkpointPin))
                    return;

                available = CountPersonalInventoryItem(
                    checkpointPin.Inventory,
                    itemId);
                if (!IsPersonalOperationLeaseCurrent(
                        lease, senderID, PersonalUseRequest, localIsHost: true) ||
                    !IsPersonalUseRequestStateCurrent(
                        lease, senderID, actorSteamId, receiptKey,
                        receiptPin, reservationPin, checkpointPin) ||
                    available != availableBeforeLookup)
                    return;

                if (!canBeUsed)
                    reason = "item is not a consumable";
                else if (available < 1)
                    reason = "item is not present in the sender inventory";
                else
                {
                    accepted = true;
                    requiresReservation = !staysOnUse;
                    if (requiresReservation)
                    {
                        reservationExpiresAt = Time.realtimeSinceStartup +
                            PersonalUseTimeoutSeconds;
                        if (!IsPersonalOperationLeaseCurrent(
                                lease, senderID, PersonalUseRequest, localIsHost: true) ||
                            !IsPersonalUseRequestStateCurrent(
                                lease, senderID, actorSteamId, receiptKey,
                                receiptPin, reservationPin, checkpointPin))
                            return;
                    }
                }
            }

            if (!IsPersonalOperationLeaseCurrent(
                    lease, senderID, PersonalUseRequest, localIsHost: true) ||
                !IsPersonalUseRequestStateCurrent(
                    lease, senderID, actorSteamId, receiptKey,
                    receiptPin, reservationPin, checkpointPin))
                return;

            // Receipt and reservation updates are committed without a native or
            // user callback between them. A replay can therefore only observe
            // the retained outcome for this exact request incarnation.
            if (requiresReservation)
            {
                personalUseReservations[actorSteamId] = new PersonalUseReservation
                {
                    Actor = checkpointPin.Actor,
                    OperationId = operationId,
                    ItemId = itemId,
                    BeforeCount = available,
                    BaselineRevision = checkpointRevision,
                    ExpiresAt = reservationExpiresAt
                };
            }

            var committedReceipt = new PersonalUseDecisionReceipt
            {
                Actor = actor,
                OperationId = operationId,
                CheckpointRevision = checkpointRevision,
                ItemId = itemId,
                Accepted = accepted,
                Reason = reason
            };
            personalUseDecisionReceipts.Add(receiptKey, committedReceipt);
            PersonalReceiptPin committedReceiptPin = PinPersonalReceipt(
                personalUseDecisionReceipts,
                receiptKey);
            PersonalReservationPin committedReservationPin = PinPersonalReservation(
                personalUseReservations,
                actorSteamId);

            if (!IsPersonalOperationLeasePassiveCurrent(
                    lease, senderID, PersonalUseRequest, localIsHost: true))
                return;
            if (!SendPersonalUseDecision(
                    senderID, operationId, checkpointRevision,
                    accepted, reason, lease,
                    () => IsPersonalUseRequestCommittedStateCurrent(
                        lease,
                        senderID,
                        actorSteamId,
                        receiptKey,
                        committedReceiptPin,
                        committedReservationPin,
                        checkpointPin)))
                return;
            LogPersonalOperation(
                lease, senderID, PersonalUseRequest, true,
                () => CoopMod.Logger.LogInfo(
                    $"[InventorySync] Personal item use {operationId} from " +
                    $"{senderID.m_SteamID} {(accepted ? "accepted" : "rejected")}: " +
                    $"item='{itemId}', checkpoint={checkpointRevision}, " +
                    $"announced_count={available}" +
                    (string.IsNullOrEmpty(reason) ? string.Empty : $", reason={reason}")));
        }

        private bool SendPersonalUseDecision(
            CSteamID target,
            uint operationId,
            uint checkpointRevision,
            bool accepted,
            string reason,
            OperationV3Lease lease,
            Func<bool> isExactStateCurrent)
        {
            if (isExactStateCurrent == null ||
                target != lease?.Sender ||
                !IsPersonalOperationLeaseCurrent(
                    lease, target, PersonalUseRequest, localIsHost: true) ||
                !isExactStateCurrent())
                return false;

            if (!InventoryOperationV3Codec.TryEncode(
                    new InventoryOperationV3Codec.PersonalUseDecision
                    {
                        OperationId = operationId,
                        CheckpointRevision = checkpointRevision,
                        Accepted = accepted,
                        Reason = reason ?? string.Empty
                    },
                    out byte[] payload))
            {
                LogPersonalOperation(
                    lease, target, PersonalUseRequest, true,
                    () => CoopMod.Logger.LogWarning(
                        "[InventorySync] Personal-use decision was not encoded " +
                        "because the bounded v3 schema refused it"));
                return false;
            }

            if (!IsPersonalOperationLeasePassiveCurrent(
                    lease, target, PersonalUseRequest, localIsHost: true) ||
                !isExactStateCurrent() ||
                !ReferenceEquals(SteamP2PManager.Instance, lease.Transport))
                return false;

            string receiptKey = PersonalUseDecisionReceiptKey(
                target.m_SteamID, operationId);
            personalUseDecisionReceipts.TryGetValue(
                receiptKey, out PersonalUseDecisionReceipt dispatchReceipt);
            bool DispatchStateCurrent() => dispatchReceipt == null
                ? !personalUseDecisionReceipts.ContainsKey(receiptKey)
                : IsSameDictionaryValue(
                    personalUseDecisionReceipts, receiptKey, dispatchReceipt);
            if (!TryCaptureInventoryResponseDispatchProof(
                    payload, lease.Session, target.m_SteamID,
                    lease.SenderContinuation, DispatchStateCurrent,
                    out Func<bool> dispatchCurrent) ||
                !lease.Transport.TrySendInventorySyncToPeerGuarded(
                    payload, lease.Session, target, isExactStateCurrent,
                    dispatchCurrent))
                return false;
            return IsPersonalOperationLeasePassiveCurrent(
                    lease, target, PersonalUseRequest, localIsHost: true) &&
                isExactStateCurrent();
        }

        private static string PersonalUseDecisionReceiptKey(
            ulong actorSteamId,
            uint operationId)
        {
            return actorSteamId + ":" + operationId;
        }

        private void RemovePersonalUseDecisionReceipts(ulong actorSteamId)
        {
            if (personalUseDecisionReceipts.Count == 0)
                return;

            string prefix = actorSteamId + ":";
            var stale = new List<string>();
            foreach (string key in personalUseDecisionReceipts.Keys)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                    stale.Add(key);
            }
            for (int i = 0; i < stale.Count; i++)
                personalUseDecisionReceipts.Remove(stale[i]);
        }

        private int CountPersonalUseDecisionReceipts(ulong actorSteamId)
        {
            string prefix = actorSteamId + ":";
            int count = 0;
            foreach (string key in personalUseDecisionReceipts.Keys)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                    count++;
            }
            return count;
        }

        private void HandlePersonalUseDecision(
            CSteamID senderID,
            InventoryOperationV3Codec.PersonalUseDecision decision,
            OperationV3Lease lease)
        {
            if (decision == null ||
                !IsPersonalOperationLeaseCurrent(
                    lease, senderID, PersonalUseDecision, localIsHost: false))
                return;

            uint operationId = decision.OperationId;
            uint checkpointRevision = decision.CheckpointRevision;
            bool accepted = decision.Accepted;
            string reason = decision.Reason ?? string.Empty;
            PendingPersonalUse pending = pendingPersonalUse;
            CharacterActorContext pendingActor = pending?.Actor;
            uint pendingOperationId = pending?.OperationId ?? 0U;
            ulong pendingHost = pending?.HostSteamId ?? 0UL;
            uint pendingBaselineRevision = pending?.BaselineRevision ?? 0U;
            bool requestSent = pending?.RequestSent ?? false;
            bool decisionReceived = pending?.DecisionReceived ?? false;
            bool previousAccepted = pending?.Accepted ?? false;
            string previousReason = pending?.DecisionReason ?? string.Empty;
            bool invocationStarted = pending?.VanillaInvocationStarted ?? false;
            CharacterHandleContinuation localActor = lease.LocalContinuation;
            bool pendingActorBound = pending != null &&
                IsCharacterActorContextBoundToLease(pendingActor, pending, lease);

            if (pending == null ||
                !pendingActorBound ||
                !requestSent ||
                pendingHost != senderID.m_SteamID ||
                pendingOperationId != operationId ||
                pendingBaselineRevision != checkpointRevision ||
                checkpointRevision != lastAcknowledgedPersonalInventoryRevision ||
                !IsPersonalUseDecisionPendingCurrent(
                    lease, senderID, pending, pendingActor,
                    pendingOperationId, pendingHost, pendingBaselineRevision,
                    requestSent, decisionReceived, previousAccepted,
                    previousReason, invocationStarted, localActor))
            {
                LogPersonalOperation(
                    lease, senderID, PersonalUseDecision, false,
                    () => CoopMod.Logger.LogWarning(
                        $"[InventorySync] Rejected stale or mismatched personal item " +
                        $"use decision: operation={operationId}, " +
                        $"checkpoint={checkpointRevision}"));
                return;
            }

            if (decisionReceived)
            {
                if (previousAccepted != accepted ||
                    !string.Equals(previousReason, reason, StringComparison.Ordinal))
                {
                    LogPersonalOperation(
                        lease, senderID, PersonalUseDecision, false,
                        () => CoopMod.Logger.LogWarning(
                            $"[InventorySync] Rejected conflicting decision for " +
                            $"personal item use {operationId}"));
                    return;
                }

                if (!accepted)
                    return;
                if (!IsPersonalUseDecisionPendingCurrent(
                        lease, senderID, pending, pendingActor,
                        pendingOperationId, pendingHost, pendingBaselineRevision,
                        requestSent, decisionReceived, previousAccepted,
                        previousReason, invocationStarted, localActor))
                    return;
                TryApplyAcceptedPersonalUse(pending, true, lease);
                IsPersonalOperationLeasePassiveCurrent(
                    lease, senderID, PersonalUseDecision, localIsHost: false);
                return;
            }

            float receivedAt = Time.realtimeSinceStartup;
            if (!IsPersonalOperationLeaseCurrent(
                    lease, senderID, PersonalUseDecision, localIsHost: false) ||
                !IsPersonalUseDecisionPendingCurrent(
                    lease, senderID, pending, pendingActor,
                    pendingOperationId, pendingHost, pendingBaselineRevision,
                    requestSent, decisionReceived, previousAccepted,
                    previousReason, invocationStarted, localActor))
                return;

            pending.DecisionReceived = true;
            pending.Accepted = accepted;
            pending.DecisionReason = reason;
            pending.DecisionReceivedAt = receivedAt;
            pending.LastRetainedFailure = string.Empty;

            if (accepted)
            {
                if (!IsPersonalUseDecisionPendingCurrent(
                        lease, senderID, pending, pendingActor,
                        pendingOperationId, pendingHost, pendingBaselineRevision,
                        requestSent, true, accepted, reason,
                        invocationStarted, localActor))
                    return;
                TryApplyAcceptedPersonalUse(pending, true, lease);
                IsPersonalOperationLeasePassiveCurrent(
                    lease, senderID, PersonalUseDecision, localIsHost: false);
                return;
            }

            if (!LogPersonalOperation(
                    lease, senderID, PersonalUseDecision, false,
                    () => CoopMod.Logger.LogWarning(
                        $"[InventorySync] Host rejected personal item use " +
                        $"{operationId}: {reason}")) ||
                !IsPersonalUseDecisionPendingCurrent(
                    lease, senderID, pending, pendingActor,
                    pendingOperationId, pendingHost, pendingBaselineRevision,
                    requestSent, true, accepted, reason,
                    invocationStarted, localActor))
                return;

            ClearPendingPersonalUse(
                pending,
                "deterministic host rejection",
                lease);
            if (!IsPersonalOperationLeasePassiveCurrent(
                    lease, senderID, PersonalUseDecision, localIsHost: false) ||
                pendingPersonalUse != null)
                return;

            GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                "[System] Could not use that item: " + reason);
            if (!IsPersonalOperationLeasePassiveCurrent(
                    lease, senderID, PersonalUseDecision, localIsHost: false) ||
                pendingPersonalUse != null)
                return;

            TrySendPersonalInventoryCheckpoint(lease);
            IsPersonalOperationLeasePassiveCurrent(
                lease, senderID, PersonalUseDecision, localIsHost: false);
        }

        private bool IsPersonalOperationLeaseCurrent(
            OperationV3Lease lease,
            CSteamID sender,
            byte subtype,
            bool localIsHost)
        {
            return IsPersonalOperationLeaseShapeCurrent(
                    lease, sender, subtype, localIsHost) &&
                IsOperationV3LeaseCurrent(lease) &&
                IsPersonalOperationLeasePassiveCurrent(
                    lease, sender, subtype, localIsHost);
        }

        private bool IsPersonalOperationLeasePassiveCurrent(
            OperationV3Lease lease,
            CSteamID sender,
            byte subtype,
            bool localIsHost)
        {
            return IsPersonalOperationLeaseShapeCurrent(
                    lease, sender, subtype, localIsHost) &&
                IsOperationV3LeasePassiveCurrent(lease);
        }

        private static bool IsPersonalOperationLeaseShapeCurrent(
            OperationV3Lease lease,
            CSteamID sender,
            byte subtype,
            bool localIsHost)
        {
            return lease != null &&
                lease.Incarnation != null &&
                lease.Sender == sender &&
                lease.Subtype == subtype &&
                lease.LocalIsHost == localIsHost &&
                lease.RequiresPersonalUseCapability &&
                lease.SenderContinuation != null &&
                lease.LocalContinuation != null;
        }

        private bool IsPersonalCheckpointHostStateCurrent(
            OperationV3Lease lease,
            CSteamID sender,
            ulong actorSteamId,
            PersonalCheckpointPin checkpoint,
            PersonalReservationPin reservation)
        {
            return IsPersonalOperationLeasePassiveCurrent(
                    lease, sender, PersonalInventoryCheckpoint, localIsHost: true) &&
                actorSteamId == lease.Sender.m_SteamID &&
                IsPersonalCheckpointPinCurrent(
                    remotePersonalInventoryCheckpoints, actorSteamId, checkpoint) &&
                IsPersonalReservationPinCurrent(
                    personalUseReservations, actorSteamId, reservation);
        }

        private bool IsPersonalCheckpointCommittedStateCurrent(
            OperationV3Lease lease,
            CSteamID sender,
            ulong actorSteamId,
            RemotePersonalInventoryCheckpoint candidate,
            PersonalReservationPin reservation,
            bool reservationRemoved)
        {
            return IsPersonalOperationLeasePassiveCurrent(
                    lease, sender, PersonalInventoryCheckpoint, localIsHost: true) &&
                actorSteamId == lease.Sender.m_SteamID &&
                IsSameDictionaryValue(
                    remotePersonalInventoryCheckpoints, actorSteamId, candidate) &&
                (reservationRemoved
                    ? !personalUseReservations.ContainsKey(actorSteamId)
                    : IsPersonalReservationPinCurrent(
                        personalUseReservations, actorSteamId, reservation));
        }

        private bool IsPersonalCheckpointResponseRecordCurrent(
            ActorOperationSessionBinding session,
            CharacterHandleContinuation actor,
            ulong actorSteamId,
            RemotePersonalInventoryCheckpoint candidate,
            uint revision,
            List<string> confirmedBagIds)
        {
            bool current = session != null && actor != null && candidate != null &&
                ReferenceEquals(candidate.Session, session) &&
                candidate.Revision == revision &&
                SameCharacterContinuation(candidate.Actor, actor) &&
                IsSameDictionaryValue(
                    remotePersonalInventoryCheckpoints, actorSteamId, candidate) &&
                SameStringList(
                    candidate.ConfirmedBagAcquisitionDropIds, confirmedBagIds);
            return current;
        }

        private bool IsPersonalUseRequestStateCurrent(
            OperationV3Lease lease,
            CSteamID sender,
            ulong actorSteamId,
            string receiptKey,
            PersonalReceiptPin receipt,
            PersonalReservationPin reservation,
            PersonalCheckpointPin checkpoint)
        {
            return IsPersonalOperationLeasePassiveCurrent(
                    lease, sender, PersonalUseRequest, localIsHost: true) &&
                actorSteamId == lease.Sender.m_SteamID &&
                IsPersonalReceiptPinCurrent(
                    personalUseDecisionReceipts, receiptKey, receipt) &&
                IsPersonalReservationPinCurrent(
                    personalUseReservations, actorSteamId, reservation) &&
                IsPersonalCheckpointPinCurrent(
                    remotePersonalInventoryCheckpoints, actorSteamId, checkpoint);
        }

        private bool IsPersonalUseRequestCommittedStateCurrent(
            OperationV3Lease lease,
            CSteamID sender,
            ulong actorSteamId,
            string receiptKey,
            PersonalReceiptPin receipt,
            PersonalReservationPin reservation,
            PersonalCheckpointPin checkpoint)
        {
            return IsPersonalOperationLeasePassiveCurrent(
                    lease, sender, PersonalUseRequest, localIsHost: true) &&
                actorSteamId == lease.Sender.m_SteamID &&
                IsPersonalReceiptPinCurrent(
                    personalUseDecisionReceipts, receiptKey, receipt) &&
                IsPersonalReservationPinCurrent(
                    personalUseReservations, actorSteamId, reservation) &&
                IsPersonalCheckpointPinCurrent(
                    remotePersonalInventoryCheckpoints, actorSteamId, checkpoint);
        }

        private bool IsPersonalCheckpointAckStateCurrent(
            OperationV3Lease lease,
            CSteamID sender,
            CharacterHandleContinuation localActor,
            CharacterHandleContinuation recordedActor,
            uint acknowledgedRevision,
            uint inFlightRevision,
            byte[] inFlightPayload,
            float sentAt,
            int retryCount,
            bool retryExhausted,
            PendingPersonalUse pending,
            CharacterActorContext pendingActor,
            uint pendingOperationId,
            ulong pendingHost,
            uint pendingBaselineRevision,
            bool pendingRequestSent,
            bool pendingDecisionReceived,
            uint pendingPostUseRevision,
            bool pendingInvocationStarted)
        {
            return IsPersonalOperationLeasePassiveCurrent(
                    lease, sender, PersonalInventoryCheckpointAck, localIsHost: false) &&
                SameCharacterContinuation(lease.LocalContinuation, localActor) &&
                SameCharacterContinuation(recordedActor, localActor) &&
                SameCharacterContinuation(personalInventoryActor, recordedActor) &&
                lastAcknowledgedPersonalInventoryRevision == acknowledgedRevision &&
                personalInventoryCheckpointInFlightRevision == inFlightRevision &&
                ReferenceEquals(personalInventoryCheckpointInFlightPayload, inFlightPayload) &&
                personalInventoryCheckpointSentAt == sentAt &&
                personalInventoryCheckpointRetryCount == retryCount &&
                personalInventoryCheckpointRetryExhausted == retryExhausted &&
                IsPersonalCheckpointAckPendingCurrent(
                    lease, sender, pending, pendingActor, pendingOperationId,
                    pendingHost, pendingBaselineRevision, pendingRequestSent,
                    pendingDecisionReceived, pendingPostUseRevision,
                    pendingInvocationStarted);
        }

        private bool IsPersonalCheckpointAckPendingCurrent(
            OperationV3Lease lease,
            CSteamID sender,
            PendingPersonalUse pending,
            CharacterActorContext pendingActor,
            uint pendingOperationId,
            ulong pendingHost,
            uint pendingBaselineRevision,
            bool pendingRequestSent,
            bool pendingDecisionReceived,
            uint pendingPostUseRevision,
            bool pendingInvocationStarted)
        {
            if (!IsPersonalOperationLeasePassiveCurrent(
                    lease, sender, PersonalInventoryCheckpointAck, localIsHost: false) ||
                !ReferenceEquals(pendingPersonalUse, pending))
                return false;
            return SameCharacterContinuation(personalInventoryActor, lease.LocalContinuation) &&
                (pending == null ||
                (ReferenceEquals(pending.Actor, pendingActor) &&
                 pending.OperationId == pendingOperationId &&
                 pending.HostSteamId == pendingHost &&
                 pending.BaselineRevision == pendingBaselineRevision &&
                 pending.RequestSent == pendingRequestSent &&
                 pending.DecisionReceived == pendingDecisionReceived &&
                 pending.PostUseCheckpointRevision == pendingPostUseRevision &&
                 pending.VanillaInvocationStarted == pendingInvocationStarted &&
                 pending.HostSteamId == sender.m_SteamID &&
                 pending.Actor != null &&
                 pending.Actor.SteamId == lease.LocalContinuation.SteamId &&
                 pending.Actor.SessionGeneration ==
                     lease.LocalContinuation.SessionGeneration &&
                 pending.Actor.AdmissionGeneration ==
                     lease.LocalContinuation.AdmissionGeneration));
        }

        private bool IsCharacterActorContextBoundToLease(
            CharacterActorContext actor,
            PendingPersonalUse pending,
            OperationV3Lease lease)
        {
            if (actor == null || pending == null || lease?.LocalContinuation == null ||
                !ReferenceEquals(pending.Actor, actor) ||
                actor.SteamId != lease.LocalContinuation.SteamId ||
                actor.SessionGeneration != lease.LocalContinuation.SessionGeneration ||
                actor.AdmissionGeneration != lease.LocalContinuation.AdmissionGeneration ||
                !IsOperationV3LeasePassiveCurrent(lease))
                return false;

            if (!actor.TryEnter(
                    out CharacterActorScope actorScope,
                    out CharacterHandleFailure _))
                return false;

            bool exactHandle;
            using (actorScope)
                exactHandle = ReferenceEquals(actorScope.Handle, lease.LocalHandle);

            return exactHandle &&
                IsOperationV3LeasePassiveCurrent(lease) &&
                ReferenceEquals(pendingPersonalUse, pending) &&
                ReferenceEquals(pending.Actor, actor);
        }

        private bool IsPersonalUseDecisionPendingCurrent(
            OperationV3Lease lease,
            CSteamID sender,
            PendingPersonalUse pending,
            CharacterActorContext pendingActor,
            uint pendingOperationId,
            ulong pendingHost,
            uint pendingBaselineRevision,
            bool requestSent,
            bool decisionReceived,
            bool accepted,
            string reason,
            bool invocationStarted,
            CharacterHandleContinuation localActor)
        {
            return IsPersonalOperationLeasePassiveCurrent(
                    lease, sender, PersonalUseDecision, localIsHost: false) &&
                SameCharacterContinuation(lease.LocalContinuation, localActor) &&
                ReferenceEquals(pendingPersonalUse, pending) &&
                pending != null && ReferenceEquals(pending.Actor, pendingActor) &&
                pending.OperationId == pendingOperationId &&
                pending.HostSteamId == pendingHost &&
                pending.BaselineRevision == pendingBaselineRevision &&
                pending.RequestSent == requestSent &&
                pending.DecisionReceived == decisionReceived &&
                pending.Accepted == accepted &&
                string.Equals(pending.DecisionReason ?? string.Empty, reason,
                    StringComparison.Ordinal) &&
                pending.VanillaInvocationStarted == invocationStarted &&
                pending.Actor != null &&
                pending.HostSteamId == sender.m_SteamID &&
                lastAcknowledgedPersonalInventoryRevision ==
                    pendingBaselineRevision &&
                pending.Actor.SteamId == localActor.SteamId &&
                pending.Actor.SessionGeneration == localActor.SessionGeneration &&
                pending.Actor.AdmissionGeneration == localActor.AdmissionGeneration;
        }

        private bool LogPersonalOperation(
            OperationV3Lease lease,
            CSteamID sender,
            byte subtype,
            bool localIsHost,
            Action log)
        {
            if (log == null ||
                !IsPersonalOperationLeasePassiveCurrent(
                    lease, sender, subtype, localIsHost))
                return false;
            log();
            return IsPersonalOperationLeasePassiveCurrent(
                lease, sender, subtype, localIsHost);
        }

        private static PersonalCheckpointPin PinPersonalCheckpoint(
            Dictionary<ulong, RemotePersonalInventoryCheckpoint> values,
            ulong actorSteamId)
        {
            values.TryGetValue(actorSteamId, out RemotePersonalInventoryCheckpoint value);
            return new PersonalCheckpointPin
            {
                Value = value,
                Actor = value?.Actor,
                Revision = value?.Revision ?? 0U,
                Inventory = value?.Inventory,
                PrimaryItems = value?.Inventory?.inventory,
                SecondaryItems = value?.Inventory?.secondary_inventory,
                InventoryJson = value?.InventoryJson,
                SecondaryJson = value?.SecondaryJson,
                SecondaryJsonValues = value?.SecondaryJson == null
                    ? null
                    : new List<string>(value.SecondaryJson)
            };
        }

        private static PersonalReservationPin PinPersonalReservation(
            Dictionary<ulong, PersonalUseReservation> values,
            ulong actorSteamId)
        {
            values.TryGetValue(actorSteamId, out PersonalUseReservation value);
            return new PersonalReservationPin
            {
                Value = value,
                Actor = value?.Actor,
                OperationId = value?.OperationId ?? 0U,
                ItemId = value?.ItemId,
                BeforeCount = value?.BeforeCount ?? 0,
                BaselineRevision = value?.BaselineRevision ?? 0U,
                ExpiresAt = value?.ExpiresAt ?? 0f
            };
        }

        private static PersonalReceiptPin PinPersonalReceipt(
            Dictionary<string, PersonalUseDecisionReceipt> values,
            string receiptKey)
        {
            values.TryGetValue(receiptKey, out PersonalUseDecisionReceipt value);
            return new PersonalReceiptPin
            {
                Value = value,
                Actor = value?.Actor,
                OperationId = value?.OperationId ?? 0U,
                CheckpointRevision = value?.CheckpointRevision ?? 0U,
                ItemId = value?.ItemId,
                Accepted = value?.Accepted ?? false,
                Reason = value?.Reason
            };
        }

        private static bool IsPersonalCheckpointPinCurrent(
            Dictionary<ulong, RemotePersonalInventoryCheckpoint> values,
            ulong actorSteamId,
            PersonalCheckpointPin pin)
        {
            if (pin == null ||
                !IsSameDictionaryValue(values, actorSteamId, pin.Value))
                return false;
            if (pin.Value == null)
                return true;
            return ReferenceEquals(pin.Value.Actor, pin.Actor) &&
                pin.Value.Revision == pin.Revision &&
                ReferenceEquals(pin.Value.Inventory, pin.Inventory) &&
                ReferenceEquals(pin.Inventory?.inventory, pin.PrimaryItems) &&
                ReferenceEquals(pin.Inventory?.secondary_inventory, pin.SecondaryItems) &&
                string.Equals(pin.Value.InventoryJson, pin.InventoryJson,
                    StringComparison.Ordinal) &&
                ReferenceEquals(pin.Value.SecondaryJson, pin.SecondaryJson) &&
                SameStringList(pin.SecondaryJson, pin.SecondaryJsonValues);
        }

        private static bool SameStringList(List<string> current, List<string> expected)
        {
            if (ReferenceEquals(current, expected))
                return true;
            if (current == null || expected == null || current.Count != expected.Count)
                return false;
            for (int i = 0; i < current.Count; i++)
            {
                if (!string.Equals(current[i], expected[i], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        private static bool IsPersonalReservationPinCurrent(
            Dictionary<ulong, PersonalUseReservation> values,
            ulong actorSteamId,
            PersonalReservationPin pin)
        {
            if (pin == null ||
                !IsSameDictionaryValue(values, actorSteamId, pin.Value))
                return false;
            if (pin.Value == null)
                return true;
            return ReferenceEquals(pin.Value.Actor, pin.Actor) &&
                pin.Value.OperationId == pin.OperationId &&
                string.Equals(pin.Value.ItemId, pin.ItemId, StringComparison.Ordinal) &&
                pin.Value.BeforeCount == pin.BeforeCount &&
                pin.Value.BaselineRevision == pin.BaselineRevision &&
                pin.Value.ExpiresAt == pin.ExpiresAt;
        }

        private static bool IsPersonalReceiptPinCurrent(
            Dictionary<string, PersonalUseDecisionReceipt> values,
            string receiptKey,
            PersonalReceiptPin pin)
        {
            if (pin == null || !IsSameDictionaryValue(values, receiptKey, pin.Value))
                return false;
            if (pin.Value == null)
                return true;
            return ReferenceEquals(pin.Value.Actor, pin.Actor) &&
                pin.Value.OperationId == pin.OperationId &&
                pin.Value.CheckpointRevision == pin.CheckpointRevision &&
                string.Equals(pin.Value.ItemId, pin.ItemId, StringComparison.Ordinal) &&
                pin.Value.Accepted == pin.Accepted &&
                string.Equals(pin.Value.Reason, pin.Reason, StringComparison.Ordinal);
        }

        private static bool IsSameDictionaryValue<TKey, TValue>(
            Dictionary<TKey, TValue> values,
            TKey key,
            TValue expected)
            where TValue : class
        {
            bool exists = values.TryGetValue(key, out TValue current);
            return expected == null
                ? !exists
                : exists && ReferenceEquals(current, expected);
        }

        // The document claim and the native tree claim must name the same worker
        // identities. It is a refusal of a decode-time substitution, not worker
        // custody: no registry or campaign head is read here, and an unreadable
        // claim fails closed.
        private static bool IsPersonalCheckpointItemClaimCurrent(
            string json, Item item)
        {
            if (item == null || string.IsNullOrEmpty(json)) return false;
            try
            {
                ItemProducerClaim decoded;
                if (IsProfileItemTreeDocument(json))
                {
                    int nodes = 0;
                    int tokens = 0;
                    int bytes = 0;
                    if (!BoundedNestedSecondaryItemJson.TryValidateWithBudget(
                            json, ItemOwnershipContext.SteamIdCharacterState,
                            ref nodes, ref tokens, ref bytes,
                            out decoded, out string _))
                        return false;
                }
                else if (!BoundedItemJson.TryValidate(
                             json, ItemOwnershipContext.SteamIdCharacterState,
                             out decoded, out string _))
                    return false;
                if (!NativeItemStateBoundary.TryClaim(
                        item, ItemOwnershipContext.SteamIdCharacterState,
                        out ItemProducerClaim native, out string _))
                    return false;

                long[] decodedIds = decoded.WorkerIds ?? new long[0];
                long[] nativeIds = native.WorkerIds ?? new long[0];
                if (decodedIds.Length != nativeIds.Length) return false;
                for (int i = 0; i < decodedIds.Length; i++)
                    if (decodedIds[i] != nativeIds[i]) return false;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsPersonalCheckpointInventoryClaimsCurrent(
            string json, Item inventory)
        {
            if (inventory == null || string.IsNullOrEmpty(json)) return false;
            if (!IsPersonalInventoryTreeEnvelope(json))
                return IsPersonalCheckpointItemClaimCurrent(json, inventory);
            try
            {
                if (!TryReadPersonalInventoryTreeEnvelope(
                        json, out int encodedSize, out List<string> itemJsons,
                        out string _) || itemJsons == null ||
                    inventory.inventory_size != encodedSize ||
                    inventory.inventory == null ||
                    inventory.inventory.Count != itemJsons.Count)
                    return false;

                bool allCurrent = true;
                for (int i = 0; i < itemJsons.Count; i++)
                {
                    Item item = inventory.inventory[i];
                    string itemJson = itemJsons[i];
                    bool current = itemJson == null
                        ? item == null
                        : IsPersonalCheckpointItemClaimCurrent(itemJson, item);
                    allCurrent = current && allCurrent;
                }
                return allCurrent;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsPersonalCheckpointItemClaimsCurrent(
            string inventoryJson,
            Item inventory,
            List<string> secondaryJson,
            List<Item> secondaryItems)
        {
            if (secondaryJson == null || secondaryItems == null ||
                secondaryJson.Count != secondaryItems.Count)
                return false;

            // Do not short-circuit after one mismatch: each staged claim gets a
            // terminal read after all callback-capable preparation has ended.
            bool allCurrent = IsPersonalCheckpointInventoryClaimsCurrent(
                inventoryJson, inventory);
            for (int i = 0; i < secondaryJson.Count; i++)
            {
                if (string.IsNullOrEmpty(secondaryJson[i]))
                    continue;
                bool current = IsPersonalCheckpointItemClaimCurrent(
                    secondaryJson[i], secondaryItems[i]);
                allCurrent = current && allCurrent;
            }
            return allCurrent;
        }

        private static bool IsPersonalCheckpointShadowListsCurrent(
            Item decodedInventory,
            Item shadow,
            List<Item> stagedPrimaryItems,
            List<Item> shadowPrimaryItems,
            List<Item> shadowSecondaryItems)
        {
            if (decodedInventory == null || shadow == null ||
                shadowPrimaryItems == null || shadowSecondaryItems == null)
                return false;

            bool decodedPrimaryIsCurrent = ReferenceEquals(
                decodedInventory.inventory, stagedPrimaryItems);
            bool shadowPrimaryIsCurrent = ReferenceEquals(
                shadow.inventory, shadowPrimaryItems);
            bool shadowSecondaryIsCurrent = ReferenceEquals(
                shadow.secondary_inventory, shadowSecondaryItems);
            bool primaryNormalizationIsCurrent = stagedPrimaryItems == null
                ? shadowPrimaryItems.Count == 0
                : ReferenceEquals(stagedPrimaryItems, shadowPrimaryItems);

            return decodedPrimaryIsCurrent && shadowPrimaryIsCurrent &&
                shadowSecondaryIsCurrent && primaryNormalizationIsCurrent;
        }

        private static bool SameCharacterContinuation(
            CharacterHandleContinuation left,
            CharacterHandleContinuation right)
        {
            return left != null && right != null &&
                ReferenceEquals(left.Handle, right.Handle) &&
                left.RegistryId == right.RegistryId &&
                left.SteamId == right.SteamId &&
                left.SessionGeneration == right.SessionGeneration &&
                left.AdmissionGeneration == right.AdmissionGeneration;
        }
    }
}
