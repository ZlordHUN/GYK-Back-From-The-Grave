using System;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Operations;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class InventorySync
    {
        private sealed class ChestResultDispatchProof
        {
            internal byte[] Payload;
            internal byte[] PayloadBytes;
            internal ActorOperationSessionBinding Session;
            internal LocalOperationAuthority Authority;
            internal CharacterHandleContinuation RequesterContinuation;
            internal ChestResultTargetPin TargetPin;
            internal ulong TargetSteamId;
            internal uint OperationId;
            internal uint Revision;
        }

        internal sealed class ChestResultTargetPin
        {
            internal bool IsNullTarget;
            internal WorldGameObject Target;
            internal WGORegistry Registry;
            internal object RegistrationIncarnation;
            internal bool UsesNativeBinding;
            internal NativeWgoIdResolver.Binding NativeBinding;
            internal long UniqueId;
            internal string ObjId;
            internal string CustomTag;
            internal bool IsRemoved;
            internal bool IsPlayer;
            internal Item Data;
            internal System.Collections.Generic.List<Item> Inventory;
            internal System.Collections.Generic.List<Item> SecondaryInventory;
            internal Transform PositionTransform;
            internal UnityEngine.Vector3 Position;
            internal bool UsesPositionIdentity;
        }

        private readonly ConditionalWeakTable<byte[], ChestResultDispatchProof>
            chestResultDispatchProofs =
                new ConditionalWeakTable<byte[], ChestResultDispatchProof>();

        private sealed class InventoryResponseDispatchProof
        {
            internal byte[] Payload;
            internal byte[] PayloadBytes;
            internal ActorOperationSessionBinding Session;
            internal LocalOperationAuthority Authority;
            internal CharacterHandleContinuation RequesterContinuation;
            internal ulong TargetSteamId;
            internal byte Subtype;
            internal uint OperationId;
            internal uint Revision;
            internal bool Accepted;
            internal string Reason;
            internal Func<bool> MessageStateIsCurrent;
        }

        private readonly ConditionalWeakTable<byte[], InventoryResponseDispatchProof>
            inventoryResponseDispatchProofs =
                new ConditionalWeakTable<byte[], InventoryResponseDispatchProof>();

        /// <summary>
        /// Capture durable local character authority and the exact protocol
        /// tuple for one targeted InventorySync response. The inbound operation
        /// lease is used only for synchronous admission; it may end while the
        /// transport retains this message for later dispatch.
        /// </summary>
        private bool TryCaptureInventoryResponseDispatchProof(
            byte[] payload,
            ActorOperationSessionBinding session,
            ulong targetSteamId,
            CharacterHandleContinuation requesterContinuation,
            Func<bool> messageStateIsCurrent,
            out Func<bool> isCurrent)
        {
            isCurrent = null;
            if (payload == null || payload.Length == 0 || session == null ||
                targetSteamId == 0UL || targetSteamId == session.LocalActorSteamId ||
                !IsInventoryResponseRequesterCurrent(
                    requesterContinuation, targetSteamId, session) ||
                !InventoryOperationV3Codec.TryDecode(
                    payload, out byte subtype, out object record))
            {
                return false;
            }

            uint operationId;
            uint revision;
            bool accepted = false;
            string reason = string.Empty;
            if (session.Role == ActorOperationSessionRole.Host &&
                subtype == InventoryOperationV3Codec.PersonalUseDecisionSubtype &&
                record is InventoryOperationV3Codec.PersonalUseDecision decision)
            {
                operationId = decision.OperationId;
                revision = decision.CheckpointRevision;
                accepted = decision.Accepted;
                reason = decision.Reason ?? string.Empty;
                if (operationId == 0U)
                    return false;
            }
            else if (session.Role == ActorOperationSessionRole.Host &&
                subtype == InventoryOperationV3Codec.PersonalInventoryCheckpointAckSubtype &&
                record is InventoryOperationV3Codec.PersonalInventoryCheckpointAck ack)
            {
                operationId = 0U;
                revision = ack.Revision;
                if (revision == 0U)
                    return false;
            }
            else if (session.Role == ActorOperationSessionRole.Client &&
                subtype == InventoryOperationV3Codec.ChestMoveResultAckSubtype &&
                record is InventoryOperationV3Codec.ChestMoveResultAck chestAck)
            {
                operationId = chestAck.OperationId;
                revision = 0U;
                if (operationId == 0U)
                    return false;
            }
            else
            {
                return false;
            }

            if (!TryCaptureLocalOperationAuthority(
                    LocalOperationAuthorityKind.InventorySnapshot,
                    out LocalOperationAuthority authority) ||
                !ReferenceEquals(authority.Session, session) ||
                authority.Session.Role != session.Role ||
                authority.Session.LocalActorSteamId == targetSteamId ||
                !IsLocalOperationAuthorityPassiveCurrent(authority))
                return false;

            var proof = new InventoryResponseDispatchProof
            {
                Payload = payload,
                PayloadBytes = (byte[])payload.Clone(),
                Session = session,
                Authority = authority,
                RequesterContinuation = requesterContinuation,
                TargetSteamId = targetSteamId,
                Subtype = subtype,
                OperationId = operationId,
                Revision = revision,
                Accepted = accepted,
                Reason = reason,
                MessageStateIsCurrent = messageStateIsCurrent
            };
            inventoryResponseDispatchProofs.Remove(payload);
            inventoryResponseDispatchProofs.Add(payload, proof);
            isCurrent = () => IsInventoryResponseDispatchProofCurrent(proof);
            if (isCurrent())
                return true;

            inventoryResponseDispatchProofs.Remove(payload);
            isCurrent = null;
            return false;
        }

        private bool IsInventoryResponseDispatchProofCurrent(
            InventoryResponseDispatchProof proof)
        {
            if (proof == null || proof.Payload == null ||
                proof.PayloadBytes == null || proof.Session == null ||
                proof.Authority == null ||
                proof.RequesterContinuation == null ||
                proof.TargetSteamId == 0UL ||
                proof.Payload.Length != proof.PayloadBytes.Length ||
                !inventoryResponseDispatchProofs.TryGetValue(
                    proof.Payload,
                    out InventoryResponseDispatchProof current) ||
                !ReferenceEquals(current, proof))
                return false;

            for (int index = 0; index < proof.Payload.Length; index++)
                if (proof.Payload[index] != proof.PayloadBytes[index])
                    return false;

            if (!InventoryOperationV3Codec.TryDecode(
                    proof.Payload, out byte subtype, out object record) ||
                subtype != proof.Subtype)
                return false;

            bool exactRecord;
            if (proof.Session.Role == ActorOperationSessionRole.Host &&
                subtype == InventoryOperationV3Codec.PersonalUseDecisionSubtype &&
                record is InventoryOperationV3Codec.PersonalUseDecision decision)
            {
                exactRecord = decision.OperationId == proof.OperationId &&
                    decision.CheckpointRevision == proof.Revision &&
                    decision.Accepted == proof.Accepted &&
                    string.Equals(decision.Reason ?? string.Empty,
                        proof.Reason ?? string.Empty, StringComparison.Ordinal);
            }
            else if (proof.Session.Role == ActorOperationSessionRole.Host &&
                subtype == InventoryOperationV3Codec.PersonalInventoryCheckpointAckSubtype &&
                record is InventoryOperationV3Codec.PersonalInventoryCheckpointAck ack)
            {
                exactRecord = ack.Revision == proof.Revision &&
                    proof.OperationId == 0U;
            }
            else if (proof.Session.Role == ActorOperationSessionRole.Client &&
                subtype == InventoryOperationV3Codec.ChestMoveResultAckSubtype &&
                record is InventoryOperationV3Codec.ChestMoveResultAck chestAck)
            {
                exactRecord = chestAck.OperationId == proof.OperationId &&
                    proof.Revision == 0U;
            }
            else
            {
                return false;
            }

            if (!exactRecord ||
                !ReferenceEquals(proof.Authority.Session, proof.Session) ||
                proof.Authority.Session.LocalActorSteamId == proof.TargetSteamId ||
                !IsInventoryResponseRequesterCurrent(
                    proof.RequesterContinuation, proof.TargetSteamId, proof.Session) ||
                !IsLocalOperationAuthorityPassiveCurrent(proof.Authority))
                return false;

            if (proof.MessageStateIsCurrent == null)
                return IsInventoryResponseRequesterCurrent(
                           proof.RequesterContinuation, proof.TargetSteamId, proof.Session) &&
                    IsLocalOperationAuthorityPassiveCurrent(proof.Authority);
            bool messageStateCurrent;
            try { messageStateCurrent = proof.MessageStateIsCurrent(); }
            catch (Exception) { return false; }
            return messageStateCurrent &&
                IsInventoryResponseRequesterCurrent(
                    proof.RequesterContinuation, proof.TargetSteamId, proof.Session) &&
                IsLocalOperationAuthorityPassiveCurrent(proof.Authority);
        }

        private static bool IsInventoryResponseRequesterCurrent(
            CharacterHandleContinuation continuation,
            ulong targetSteamId,
            ActorOperationSessionBinding session)
        {
            if (continuation == null || session == null || targetSteamId == 0UL ||
                targetSteamId == session.LocalActorSteamId ||
                continuation.SteamId != targetSteamId ||
                !SteamIdCharacterResolver.TryResume(
                    continuation, out SteamIdCharacterHandle handle, out _))
                return false;
            return handle != null && handle.SteamId == targetSteamId;
        }

        /// <summary>
        /// Capture a host's durable world/character authority and the exact
        /// addressed or canonical result fields before a reliable queue can
        /// outlive the operation scope that produced the result.
        /// </summary>
        private bool TryCaptureChestResultDispatchProof(
            byte[] payload,
            ActorOperationSessionBinding session,
            ulong targetSteamId,
            uint operationId,
            uint revision,
            WorldGameObject target,
            ChestResultTargetPin retainedTargetPin,
            LocalOperationAuthority capturedAuthority,
            CharacterHandleContinuation requesterContinuation,
            out Func<bool> isCurrent)
        {
            isCurrent = null;
            if (payload == null || payload.Length == 0 || session == null ||
                session.Role != ActorOperationSessionRole.Host ||
                !InventoryOperationV3Codec.TryDecode(
                    payload, out byte subtype, out object record) ||
                subtype != InventoryOperationV3Codec.ChestMoveResultSubtype ||
                !(record is InventoryOperationV3Codec.ChestMoveResult result) ||
                result.TargetSteamId != targetSteamId ||
                result.OperationId != operationId || result.Revision != revision)
            {
                return false;
            }

            bool addressedResult = operationId != 0U;
            if ((addressedResult &&
                 (targetSteamId == 0UL ||
                  targetSteamId == session.LocalActorSteamId ||
                  !IsInventoryResponseRequesterCurrent(
                      requesterContinuation, targetSteamId, session))) ||
                (!addressedResult && targetSteamId != 0UL))
                return false;

            ChestResultTargetPin targetPin = retainedTargetPin;
            if (targetPin == null &&
                !TryCaptureChestResultTargetPin(
                    target, result.Accepted, result.HasEntry,
                    out targetPin))
                return false;
            if (!IsChestResultTargetPinCurrent(targetPin, result.HasEntry))
                return false;

            LocalOperationAuthority authority = capturedAuthority;
            if ((authority == null && !TryCaptureLocalOperationAuthority(
                    LocalOperationAuthorityKind.InventorySnapshot,
                    out authority)) ||
                !ReferenceEquals(authority.Session, session) ||
                authority.Session.Role != ActorOperationSessionRole.Host ||
                authority.Session.LocalActorSteamId != authority.Session.HostSteamId ||
                !IsLocalOperationAuthorityPassiveCurrent(authority))
            {
                return false;
            }

            var proof = new ChestResultDispatchProof
            {
                Payload = payload,
                PayloadBytes = (byte[])payload.Clone(),
                Session = session,
                Authority = authority,
                RequesterContinuation = addressedResult ? requesterContinuation : null,
                TargetPin = targetPin,
                TargetSteamId = targetSteamId,
                OperationId = operationId,
                Revision = revision
            };
            chestResultDispatchProofs.Remove(payload);
            chestResultDispatchProofs.Add(payload, proof);
            isCurrent = () => IsChestResultDispatchProofCurrent(proof);
            if (isCurrent())
                return true;

            chestResultDispatchProofs.Remove(payload);
            isCurrent = null;
            return false;
        }

        private bool IsChestResultDispatchProofCurrent(
            ChestResultDispatchProof proof)
        {
            if (proof == null || proof.Payload == null ||
                proof.PayloadBytes == null || proof.Session == null ||
                proof.Authority == null ||
                (proof.OperationId != 0U && proof.RequesterContinuation == null) ||
                proof.Payload.Length != proof.PayloadBytes.Length ||
                !chestResultDispatchProofs.TryGetValue(
                    proof.Payload,
                    out ChestResultDispatchProof current) ||
                !ReferenceEquals(current, proof))
                return false;

            for (int index = 0; index < proof.Payload.Length; index++)
                if (proof.Payload[index] != proof.PayloadBytes[index])
                    return false;

            return InventoryOperationV3Codec.TryDecode(
                       proof.Payload,
                       out byte subtype,
                       out object record) &&
                   subtype == InventoryOperationV3Codec.ChestMoveResultSubtype &&
                   record is InventoryOperationV3Codec.ChestMoveResult result &&
                   result.TargetSteamId == proof.TargetSteamId &&
                   result.OperationId == proof.OperationId &&
                   result.Revision == proof.Revision &&
                   (proof.OperationId == 0U
                       ? result.TargetSteamId == 0UL
                       : IsInventoryResponseRequesterCurrent(
                           proof.RequesterContinuation, proof.TargetSteamId, proof.Session)) &&
                   ReferenceEquals(proof.Authority.Session, proof.Session) &&
                   proof.Authority.Session.Role == ActorOperationSessionRole.Host &&
                   proof.Authority.Session.LocalActorSteamId ==
                       proof.Authority.Session.HostSteamId &&
                   IsChestResultTargetPinCurrent(proof.TargetPin, result.HasEntry) &&
                   IsLocalOperationAuthorityPassiveCurrent(proof.Authority) &&
                   (proof.OperationId == 0U ||
                    IsInventoryResponseRequesterCurrent(
                        proof.RequesterContinuation, proof.TargetSteamId, proof.Session));
        }

        private bool TryCaptureChestResultTargetPin(
            WorldGameObject target,
            bool accepted,
            bool resultHasEntry,
            out ChestResultTargetPin pin) =>
            TryCaptureChestResultTargetPin(
                target, accepted, resultHasEntry, null, out pin);

        private bool TryCaptureChestResultTargetPin(
            WorldGameObject target,
            bool accepted,
            bool resultHasEntry,
            NativeWgoIdResolver.Binding? retainedNativeBinding,
            out ChestResultTargetPin pin)
        {
            pin = null;
            if (ReferenceEquals(target, null))
            {
                // An unaddressed refusal can be sent without a native chest.
                // An accepted result must name the exact registered chest it
                // committed, and an entry cannot be emitted without that target.
                if (accepted || resultHasEntry)
                    return false;
                pin = new ChestResultTargetPin { IsNullTarget = true };
                return true;
            }

            if (target == null)
                return false;

            if (target.is_removed || target.is_player)
                return false;

            long uniqueId = target.unique_id;
            string objId = target.obj_id ?? string.Empty;
            string customTag = target.custom_tag ?? string.Empty;
            Item data = target.data;
            System.Collections.Generic.List<Item> inventory = data?.inventory;
            System.Collections.Generic.List<Item> secondaryInventory =
                data?.secondary_inventory;
            Transform positionTransform = null;
            UnityEngine.Vector3 position = default;
            bool usesPositionIdentity = uniqueId <= 0L &&
                string.IsNullOrEmpty(customTag);
            if (usesPositionIdentity)
            {
                positionTransform = target.transform;
                if (ReferenceEquals(positionTransform, null))
                    return false;
                position = positionTransform.position;
            }

            WGORegistry registry = null;
            object registrationIncarnation = null;
            NativeWgoIdResolver.Binding nativeBinding = default;
            bool usesNativeBinding = uniqueId > 0L;
            if (usesNativeBinding)
            {
                if (retainedNativeBinding.HasValue)
                {
                    nativeBinding = retainedNativeBinding.Value;
                    if (!ReferenceEquals(nativeBinding.Target, target) ||
                        !NativeWgoIdResolver.IsCurrentTarget(
                            nativeBinding, target))
                        return false;
                }
                else if (!NativeWgoIdResolver.TryBindCurrentTarget(
                             target, out nativeBinding) ||
                    !NativeWgoIdResolver.IsCurrentTarget(
                        nativeBinding, target))
                {
                    return false;
                }
            }
            else
            {
                registry = WGORegistry.Instance;
                if (registry == null ||
                    !registry.TryCaptureCurrentRegistrationIncarnation(
                        target, uniqueId, out registrationIncarnation))
                    return false;
            }

            pin = new ChestResultTargetPin
            {
                Target = target,
                Registry = registry,
                RegistrationIncarnation = registrationIncarnation,
                UsesNativeBinding = usesNativeBinding,
                NativeBinding = nativeBinding,
                UniqueId = uniqueId,
                ObjId = objId,
                CustomTag = customTag,
                IsRemoved = target.is_removed,
                IsPlayer = target.is_player,
                Data = data,
                Inventory = inventory,
                SecondaryInventory = secondaryInventory,
                PositionTransform = positionTransform,
                Position = position,
                UsesPositionIdentity = usesPositionIdentity
            };
            return IsChestResultTargetPinCurrent(pin, resultHasEntry);
        }

        private static bool IsChestResultTargetPinCurrent(
            ChestResultTargetPin pin,
            bool resultHasEntry)
        {
            if (pin == null)
                return false;
            if (pin.IsNullTarget)
                return pin.Target == null && pin.Registry == null &&
                    !resultHasEntry;

            WorldGameObject target = pin.Target;
            if (target == null || pin.IsRemoved || pin.IsPlayer ||
                target.unique_id != pin.UniqueId ||
                !string.Equals(target.obj_id ?? string.Empty, pin.ObjId,
                    StringComparison.Ordinal) ||
                !string.Equals(target.custom_tag ?? string.Empty, pin.CustomTag,
                    StringComparison.Ordinal) ||
                target.is_removed != pin.IsRemoved ||
                target.is_player != pin.IsPlayer ||
                !ReferenceEquals(target.data, pin.Data) ||
                !ReferenceEquals(pin.Data?.inventory, pin.Inventory) ||
                !ReferenceEquals(pin.Data?.secondary_inventory,
                    pin.SecondaryInventory))
                return false;

            if (pin.UsesNativeBinding)
            {
                if (!ReferenceEquals(pin.NativeBinding.Target, target) ||
                    !NativeWgoIdResolver.IsCurrentTarget(
                        pin.NativeBinding, target))
                    return false;
            }
            else if (pin.Registry == null ||
                     !ReferenceEquals(WGORegistry.Instance, pin.Registry) ||
                     !pin.Registry.IsCurrentRegistrationIncarnation(
                         target, pin.UniqueId, pin.RegistrationIncarnation))
            {
                return false;
            }

            if (!pin.UsesPositionIdentity)
                return true;
            Transform currentTransform = target.transform;
            return ReferenceEquals(currentTransform, pin.PositionTransform) &&
                !ReferenceEquals(currentTransform, null) &&
                currentTransform.position == pin.Position;
        }


    }
}
