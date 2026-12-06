using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Decision 95 (K-Q2): the immediate removal of a shared building ("_place" objects and removals without HP work).
    // A member does not run that branch: it sends a removal request (sub-type 25) carrying the operation id, the
    // object's unique id and the incarnation it holds. The host checks the sender, the target and the dismantle rule
    // (RemovalRules.DecideHost), then runs the native branch once: the native DropItems creates the refund as host
    // ground drops, and the native DestroyMe sends the one destroy notice. A host's own removal takes the same path
    // without a request. A timed removal craft stays native (note EL).
    //
    // WP-8-S11r: another player's removal of a station that runs a paid craft is refused (CraftSync.CancelCustody.cs). The
    // game whose player pressed remove asks its own rule first, for a start only, before anything is requested or run
    // (DecideNativeMarkForRemoval): for the host's own player that is the whole check, and a guest's game refuses only where
    // it cannot read its record, because it cannot tell a host worker's craft from another player's. The host judges every
    // request again by the payer it has on record, just before it runs the game's removal (HostMayRunPlayersRemoval, called
    // from HandleRemovalRequest and, for a start, HandleTimedRemovalRequest), and answers a refusal with a refusal frame
    // (sub-type 28) whose code tells the guest why. A pending removal's switch-off is never refused.
    public partial class SpawnSync
    {
        private const byte SubRemovalRequest = 25;
        private const byte SubRemovalRefusal = 28;

        private readonly RemovalLedger removals = new RemovalLedger();
        private readonly Dictionary<long, PendingRemovalRequest> pendingRemovals = new Dictionary<long, PendingRemovalRequest>();
        private long lastRemovalOpId;

        // True while the host runs the native branch for an approved removal, so the prefix lets that call through.
        private static bool hostRemovalApplying;

        /// <summary>
        /// The MarkForRemoval prefix. Returns true when the native call must run, false when this call was handed to the
        /// host (a member's request) or refused. Offline, a timed removal and a personal object keep the native call.
        /// </summary>
        internal static bool MayRunNativeMarkForRemoval(WorldGameObject wgo)
        {
            if (wgo == null || hostRemovalApplying) return true;
            SpawnSync sync = Instance;
            if (sync == null) return true;
            return sync.DecideNativeMarkForRemoval(wgo);
        }

        private bool DecideNativeMarkForRemoval(WorldGameObject wgo)
        {
            if (!IsSyncEnabled || !IsOnline) return true;
            if (wgo.is_removed) return false;
            // WP-8-S11r: a removal that starts (the switch-off of a pending one never) is not run for a station that runs
            // another player's paid craft. The host's own press is judged here too; a guest's request is judged again by
            // the host, which holds the payer on record. A call this game made on the host's behalf passed the guard above.
            if (!wgo.is_removing && !(CraftSync.Instance?.MayStartStationRemoval(wgo) ?? true)) return false;

            RemovalReading reading = ReadRemoval(wgo);
            RemovalBranch branch = RemovalRules.Classify(reading);
            bool shared = WGOStateSync.IsAdmittedWorldObject(wgo);
            // Decision 107: a shared timed removal (start or cancel) is the host's, whoever clicks.
            if (shared && TimedRemovalRules.IsTimedDefinition(reading)) return TimedMark(wgo, reading.IsRemoving);
            if (IsHost) return HostRemoval(wgo, reading, branch, shared);
            return MemberRemoval(wgo, branch, shared);
        }

        private static RemovalReading ReadRemoval(WorldGameObject wgo)
        {
            string objId = wgo.obj_id ?? string.Empty;
            ObjectCraftDefinition removeDefinition = BuildModeLogics.GetObjectRemoveCraftDefinition(objId);
            bool placeSuffix = objId.EndsWith(RemovalRules.PlaceSuffix, StringComparison.InvariantCulture);
            ObjectCraftDefinition putDefinition = removeDefinition != null && placeSuffix
                ? BuildModeLogics.GetObjectPutCraftDefinition(objId)
                : null;
            return new RemovalReading
            {
                IsRemoving = wgo.is_removing,
                RemoveDefinitionPresent = removeDefinition != null,
                Locked = removeDefinition != null && removeDefinition.IsLocked(),
                PlaceSuffix = placeSuffix,
                PutDefinitionPresent = putDefinition != null,
                RemoveWithoutHpWork = removeDefinition != null && removeDefinition.is_remove_without_hp_work
            };
        }

        // The host's own immediate removal: the same checks as a request, with the host as sender and its own copy as
        // the revision. Apply lets the native branch run once; anything else keeps the native behaviour.
        private bool HostRemoval(WorldGameObject wgo, RemovalReading reading, RemovalBranch branch, bool shared)
        {
            if (!shared || !RemovalRules.IsImmediate(branch) || !RemovalRules.DismantleRuleHolds(reading))
                return true;
            ulong self = SteamUser.GetSteamID().m_SteamID;
            long opId = NextRemovalOpId();
            var facts = new RemovalFacts
            {
                SenderAdmitted = true,
                Present = true,
                SharedTarget = true,
                RevisionMatches = true,
                DismantleOk = true,
                Immediate = true
            };
            RemovalHostVerdict verdict = RemovalRules.DecideHost(removals, self, opId, wgo.unique_id, facts, out RemovalRefusal refusal);
            if (verdict != RemovalHostVerdict.Apply)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} The host's own removal of uid={wgo.unique_id} was refused: {refusal}");
                return false;
            }
            return true;
        }

        private bool MemberRemoval(WorldGameObject wgo, RemovalBranch branch, bool shared)
        {
            long uniqueId = wgo.unique_id;
            uint incarnation = 0U;
            bool hasIncarnation = WGOStateSync.Instance != null &&
                                  WGOStateSync.Instance.TryGetIncarnation(uniqueId, out incarnation) && incarnation != 0U;
            float now = Time.realtimeSinceStartup;
            bool pending = pendingRemovals.TryGetValue(uniqueId, out PendingRemovalRequest waiting) && now < waiting.DeadlineAt;
            RemovalMemberAction action = RemovalRules.DecideMember(true, shared, RemovalRules.IsImmediate(branch), hasIncarnation, pending);
            if (RemovalRules.NativeRunsFor(action)) return true;
            if (action == RemovalMemberAction.Hold) return false;
            if (action == RemovalMemberAction.Skip)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Removal of uid={uniqueId} not sent: no incarnation is known for it");
                return false;
            }

            if (pendingRemovals.Count >= RemovalRules.MaxRecords) PruneExpiredRemovals(now);
            long opId = NextRemovalOpId();
            object syncOperation = CaptureSyncSequenceOperation();
            if (!SendRemovalRequest(SubRemovalRequest, opId, uniqueId, incarnation, syncOperation))
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Removal of uid={uniqueId} could not be sent; nothing was removed");
                return false;
            }
            pendingRemovals[uniqueId] = new PendingRemovalRequest
            {
                OpId = opId, DeadlineAt = now + RemovalRules.MemberWaitSeconds, Target = wgo,
                Incarnation = incarnation, ActorSteamId = LocalSteamId(), SyncOperation = syncOperation
            };
            CoopMod.Logger.LogInfo($"{LogPrefix} Requested removal: temp_uid={opId}, uid={uniqueId}, incarnation={incarnation}");
            return false;
        }

        private void PruneExpiredRemovals(float now)
        {
            var expired = new List<long>();
            foreach (KeyValuePair<long, PendingRemovalRequest> entry in pendingRemovals)
                if (now >= entry.Value.DeadlineAt) expired.Add(entry.Key);
            foreach (long uniqueId in expired) pendingRemovals.Remove(uniqueId);
        }

        private long NextRemovalOpId()
        {
            if (lastRemovalOpId >= long.MaxValue - 1L) return 0L;
            lastRemovalOpId++;
            return lastRemovalOpId;
        }

        private bool SendRemovalRequest(byte subType, long opId, long uniqueId, uint incarnation, object operation)
        {
            if (operation == null || opId <= 0L || !TryReserveNextSequence(operation, out uint sequence)) return false;
            using (var stream = new MemoryStream(40))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(subType);
                writer.Write(sequence);
                writer.Write(opId);
                writer.Write(uniqueId);
                writer.Write(incarnation);
                writer.Flush();
                SteamP2PManager.Instance?.SendSpawnSyncToHost(stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(operation));
            }
            return true;
        }

        private void SendRemovalRefusal(CSteamID recipient, long opId, long uniqueId, uint incarnation,
            RemovalRequestRefusalCode refusal, object operation)
        {
            if (recipient == CSteamID.Nil || operation == null ||
                !TryReserveNextSequence(operation, out uint sequence)) return;
            using (var stream = new MemoryStream(40))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(PayloadVersion);
                writer.Write(SubRemovalRefusal);
                writer.Write(sequence);
                RemovalRefusalFrameCodec.Write(writer, opId, uniqueId, incarnation, refusal);
                writer.Flush();
                SteamP2PManager.Instance?.SendSpawnSyncToPeer(recipient, stream.ToArray(),
                    () => IsSyncSequenceOperationCurrent(operation));
            }
        }

        private void HandleRemovalRequest(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            object operation = CaptureSyncSequenceOperation();
            if (operation == null) return;
            Func<string> admitted = CaptureSenderSessionGuard(senderID, false, operation);

            long opId = reader.ReadInt64();
            long uniqueId = reader.ReadInt64();
            uint incarnation = reader.ReadUInt32();
            if (opId <= 0L || uniqueId <= 0L || incarnation == 0U) return;

            ulong sender = senderID.m_SteamID;
            WorldGameObject target = WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false);
            bool present = target != null && !target.is_removed;
            RemovalReading reading = present ? ReadRemoval(target) : default(RemovalReading);
            bool revision = WGOStateSync.Instance != null &&
                            WGOStateSync.Instance.TryGetIncarnation(uniqueId, out uint held) && held == incarnation;
            var facts = new RemovalFacts
            {
                SenderAdmitted = admitted() == null,
                Present = present,
                SharedTarget = present && WGOStateSync.IsAdmittedWorldObject(target),
                RevisionMatches = revision,
                DismantleOk = present && RemovalRules.DismantleRuleHolds(reading),
                Immediate = present && RemovalRules.IsImmediate(RemovalRules.Classify(reading))
            };
            // The craft custody check is read-only. Run it after the sender and target facts are captured but before the
            // removal ledger records an Apply, so a rejected intent is not mistaken for a completed removal on replay.
            if (facts.SenderAdmitted && facts.Present && facts.SharedTarget && facts.RevisionMatches &&
                facts.DismantleOk && facts.Immediate &&
                !HostMayRunPlayersRemoval(target, sender, opId, "removal", out RemovalRequestRefusalCode custodyRefusal))
            {
                SendRemovalRefusal(senderID, opId, uniqueId, incarnation, custodyRefusal, operation);
                return;
            }
            RemovalHostVerdict verdict = RemovalRules.DecideHost(removals, sender, opId, uniqueId, facts, out RemovalRefusal refusal);
            if (verdict == RemovalHostVerdict.AlreadyDone)
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Removal temp_uid={opId} from {senderID} was already applied; nothing is refunded again");
                return;
            }
            if (verdict != RemovalHostVerdict.Apply)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Refused removal from {senderID}: temp_uid={opId}, uid={uniqueId}, reason={refusal}");
                if (admitted() == null)
                    SendRemovalRefusal(senderID, opId, uniqueId, incarnation, RemovalRequestRefusalCode.HostRejected, operation);
                return;
            }
            ApplyRemovalOnHost(target);
            if (!target.is_removed && !target.is_removing)
                SendRemovalRefusal(senderID, opId, uniqueId, incarnation,
                    RemovalRequestRefusalCode.HostRejected, operation);
            CoopMod.Logger.LogInfo($"{LogPrefix} Applied removal from {senderID}: temp_uid={opId}, uid={uniqueId}");
        }

        private void HandleRemovalRefusal(BinaryReader reader, CSteamID senderID)
        {
            if (!CheckSequence(reader, senderID)) return;
            if (!RemovalRefusalFrameCodec.TryRead(reader, out long opId, out long uniqueId,
                    out uint incarnation, out RemovalRequestRefusalCode refusal)) return;
            if (!pendingRemovals.TryGetValue(uniqueId, out PendingRemovalRequest pending) || pending == null ||
                Time.realtimeSinceStartup >= pending.DeadlineAt || pending.SyncOperation == null ||
                pending.ActorSteamId != LocalSteamId() || !IsSyncSequenceOperationCurrent(pending.SyncOperation)) return;
            WorldGameObject current = WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false);
            bool currentIncarnation = WGOStateSync.Instance != null &&
                WGOStateSync.Instance.TryGetIncarnation(uniqueId, out uint held) && held == incarnation;
            bool targetCurrent = current != null && !current.is_removed && current.unique_id == uniqueId &&
                WGOStateSync.IsAdmittedWorldObject(current) && currentIncarnation;
            if (!RemovalRefusalPolicy.TryConsume(pendingRemovals, opId, uniqueId, incarnation,
                    LocalSteamId(), current, true, targetCurrent)) return;

            // Another player's paid craft gets the line of the pressing game's own refusal; a host that could not prove who paid
            // says so; any other refusal asks for another try.
            string message = refusal == RemovalRequestRefusalCode.ForeignPaidCraft
                ? CraftSync.ForeignRemovalLine
                : refusal == RemovalRequestRefusalCode.OwnershipNotProven
                    ? "The host could not verify who owns this craft's materials."
                    : "The host could not apply that removal. Try again.";
            CoopMod.Logger.LogInfo($"{LogPrefix} Host refused removal temp_uid={opId}, uid={uniqueId}, reason={refusal}");
            CraftSync.Instance?.ReportHostRemovalRefusal(current, message);
        }

        // WP-8-S11r: the host's check by the payer it has on record, run for a player's request just before the game's
        // removal. It reads only. A refusal changes nothing and is not written to the replay ledger, because the caller runs
        // this before the ledger's decision; the code says whether a host record named another player as the payer
        // (ForeignPaidCraft) or nothing proved who paid (OwnershipNotProven), for the guest's line.
        private bool HostMayRunPlayersRemoval(WorldGameObject target, ulong sender, long opId, string what,
            out RemovalRequestRefusalCode refusalCode)
        {
            refusalCode = RemovalRequestRefusalCode.OwnershipNotProven;
            CraftSync craft = CraftSync.Instance;
            if (craft == null || craft.MayHostRunStationRemoval(target, sender, out string refusal,
                    out CraftSync.HostRemovalRefusal reason)) return true;
            if (reason == CraftSync.HostRemovalRefusal.ForeignPaidCraft)
                refusalCode = RemovalRequestRefusalCode.ForeignPaidCraft;
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} Refused {what} from {sender}: temp_uid={opId}, uid={target?.unique_id}, reason={refusal}");
            return false;
        }

        // The native branch runs once on the host: its DropItems creates the refund as host ground drops and its DestroyMe
        // sends the one destroy notice. The guard lets the prefix pass this call through.
        private static void ApplyRemovalOnHost(WorldGameObject target)
        {
            hostRemovalApplying = true;
            try
            {
                target.MarkForRemoval();
            }
            finally
            {
                hostRemovalApplying = false;
            }
        }
    }
}
