using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Decisions 107 and 109: a timed removal of a shared object is run by the host. A member's remove click sends a start
    // request (sub-type 26) or, on a removal already running, a cancel request (sub-type 27); the member runs neither
    // natively. The host runs the native start or cancel once on its copy, the native start drops the station's in-progress
    // craft needs once as host ground drops, and the state reaches the members (combat sub-type 33, CombatSync.Dismantle.cs).
    // The dismantling work is summed by CombatSync (32); the host's completion is the native ProcessRemove, so the output
    // refund lands once as host ground drops and the native destroy is the one notice. Anyone may cancel (decision 109), and a
    // cancel refunds nothing (CancelRemovalCraft calls End(), which drops nothing).
    public partial class SpawnSync
    {
        private const byte SubTimedRemovalStart = 26;
        private const byte SubTimedRemovalCancel = 27;

        // The host's sum of dismantling work on the timed removals it runs (CombatSync.Dismantle.cs sums into it).
        private readonly RemovalWorkSum dismantleSum = new RemovalWorkSum();

        /// <summary>
        /// The member's timed mark: a start or a cancel request to the host. The native call never runs for a shared timed
        /// removal here. The host applies its own mark through the same checks and the native call under the guard.
        /// </summary>
        internal bool TimedMark(WorldGameObject wgo, bool removing)
        {
            long uniqueId = wgo.unique_id;
            if (IsHost)
            {
                HostTimedMark(wgo, removing);
                return false;
            }
            uint incarnation = 0U;
            bool hasIncarnation = WGOStateSync.Instance != null &&
                                  WGOStateSync.Instance.TryGetIncarnation(uniqueId, out incarnation) && incarnation != 0U;
            float now = Time.realtimeSinceStartup;
            bool pending = pendingRemovals.TryGetValue(uniqueId, out PendingRemovalRequest waiting) && now < waiting.DeadlineAt;
            TimedRemovalAction action = TimedRemovalRules.DecideMember(true, hasIncarnation, pending, removing);
            if (action == TimedRemovalAction.Hold) return false;
            if (action == TimedRemovalAction.Skip)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Timed removal of uid={uniqueId} not sent: no incarnation is known for it");
                return false;
            }

            if (pendingRemovals.Count >= RemovalRules.MaxRecords) PruneExpiredRemovals(now);
            byte subType = action == TimedRemovalAction.Cancel ? SubTimedRemovalCancel : SubTimedRemovalStart;
            long opId = NextRemovalOpId();
            object syncOperation = CaptureSyncSequenceOperation();
            if (!SendRemovalRequest(subType, opId, uniqueId, incarnation, syncOperation))
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Timed removal of uid={uniqueId} could not be sent; nothing changed");
                return false;
            }
            pendingRemovals[uniqueId] = new PendingRemovalRequest
            {
                OpId = opId, DeadlineAt = now + RemovalRules.MemberWaitSeconds, Target = wgo,
                Incarnation = incarnation, ActorSteamId = LocalSteamId(), SyncOperation = syncOperation
            };
            CoopMod.Logger.LogInfo($"{LogPrefix} Requested timed removal {action}: " +
                $"temp_uid={opId}, uid={uniqueId}, incarnation={incarnation}");
            return false;
        }

        private void HostTimedMark(WorldGameObject wgo, bool removing)
        {
            ulong self = SteamUser.GetSteamID().m_SteamID;
            long opId = NextRemovalOpId();
            var facts = new TimedRemovalFacts
            {
                SenderAdmitted = true,
                Present = true,
                SharedTarget = true,
                RevisionMatches = true,
                Timed = true,
                Removing = removing
            };
            RemovalHostVerdict verdict = TimedRemovalRules.DecideTimed(removals, self, opId, wgo.unique_id, removing, facts,
                out RemovalRefusal refusal);
            if (verdict != RemovalHostVerdict.Apply)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} The host's own timed removal of uid={wgo.unique_id} was refused: {refusal}");
                return;
            }
            ApplyTimedOnHost(wgo, removing);
        }

        /// <summary>
        /// Runs the native start (cancel false) or cancel (cancel true) once on the host's copy, then broadcasts the state.
        /// A start that the host cannot track (the table is full) is not run, so nothing is dropped.
        /// </summary>
        internal void ApplyTimedOnHost(WorldGameObject target, bool cancel)
        {
            long uniqueId = target.unique_id;
            uint incarnation = 0U;
            if (WGOStateSync.Instance != null)
                WGOStateSync.Instance.TryGetIncarnation(uniqueId, out incarnation);
            if (!cancel && (incarnation == 0U || !dismantleSum.Track(uniqueId, incarnation)))
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Timed removal of uid={uniqueId} not started: no work record is free");
                return;
            }

            hostRemovalApplying = true;
            try
            {
                target.MarkForRemoval();
            }
            finally
            {
                hostRemovalApplying = false;
            }

            if (cancel)
            {
                dismantleSum.Untrack(uniqueId);
                if (target.is_removing)
                {
                    CoopMod.Logger.LogWarning($"{LogPrefix} Cancel of timed removal uid={uniqueId} did not apply");
                    return;
                }
                CombatSync.Instance?.BroadcastDismantleState(target, RemovalWorkFrameCodec.StateCancelled);
                CoopMod.Logger.LogInfo($"{LogPrefix} Cancelled timed removal uid={uniqueId} for everyone; nothing is refunded");
                return;
            }

            if (!target.is_removing)
            {
                dismantleSum.Untrack(uniqueId);
                CoopMod.Logger.LogWarning($"{LogPrefix} Start of timed removal uid={uniqueId} did not apply");
                return;
            }
            CombatSync.Instance?.BroadcastDismantleState(target, RemovalWorkFrameCodec.StateDismantling);
            CoopMod.Logger.LogInfo($"{LogPrefix} Started timed removal uid={uniqueId} on the host");
        }

        private void HandleTimedRemovalRequest(BinaryReader reader, CSteamID senderID, bool cancel)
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
            var facts = new TimedRemovalFacts
            {
                SenderAdmitted = admitted() == null,
                Present = present,
                SharedTarget = present && WGOStateSync.IsAdmittedWorldObject(target),
                RevisionMatches = revision,
                Timed = present && TimedRemovalRules.IsTimedDefinition(reading),
                Removing = present && reading.IsRemoving
            };
            // A failed custody check is an intent refusal, not an applied removal. Keep it out of the replay ledger.
            if (!cancel && facts.SenderAdmitted && facts.Present && facts.SharedTarget && facts.RevisionMatches &&
                facts.Timed && !facts.Removing &&
                !HostMayRunPlayersRemoval(target, sender, opId, "timed removal", out RemovalRequestRefusalCode custodyRefusal))
            {
                SendRemovalRefusal(senderID, opId, uniqueId, incarnation, custodyRefusal, operation);
                return;
            }
            RemovalHostVerdict verdict = TimedRemovalRules.DecideTimed(removals, sender, opId, uniqueId, cancel, facts,
                out RemovalRefusal refusal);
            if (verdict == RemovalHostVerdict.AlreadyDone)
            {
                CoopMod.Logger.LogInfo($"{LogPrefix} Timed removal temp_uid={opId} from {senderID} was already applied; nothing changes again");
                return;
            }
            if (verdict != RemovalHostVerdict.Apply)
            {
                CoopMod.Logger.LogWarning($"{LogPrefix} Refused timed removal from {senderID}: temp_uid={opId}, uid={uniqueId}, reason={refusal}");
                if (admitted() == null)
                    SendRemovalRefusal(senderID, opId, uniqueId, incarnation,
                        RemovalRequestRefusalCode.HostRejected, operation);
                return;
            }
            ApplyTimedOnHost(target, cancel);
            if (!cancel && !target.is_removing)
                SendRemovalRefusal(senderID, opId, uniqueId, incarnation,
                    RemovalRequestRefusalCode.HostRejected, operation);
        }

        /// <summary>
        /// The host's check for a member's dismantling delta (combat sub-type 32): a running shared timed removal of this
        /// incarnation, from an admitted sender, summed once per sequence. Returns the target when the amount is summed.
        /// </summary>
        internal bool TryAdmitDismantleDelta(long uniqueId, uint incarnation, ulong sender, bool senderAdmitted,
            uint workSequence, float amount, out WorldGameObject target)
        {
            target = WorldMap.GetWorldGameObjectByUniqueId(uniqueId, false);
            if (!senderAdmitted || target == null || target.is_removed || !target.is_removing) return false;
            if (!WGOStateSync.IsAdmittedWorldObject(target) || !TimedRemovalRules.IsTimedDefinition(ReadRemoval(target)))
                return false;
            if (WGOStateSync.Instance == null || !WGOStateSync.Instance.TryGetIncarnation(uniqueId, out uint held) || held != incarnation)
                return false;
            return dismantleSum.Apply(uniqueId, incarnation, sender, workSequence, amount) == RemovalWorkRefusal.None;
        }

        /// <summary>The contributors' summed sequences on a removal, for the host's state broadcast.</summary>
        internal List<RemovalContributor> DismantleContributors(long uniqueId) =>
            dismantleSum.ContributorsOf(uniqueId, RemovalWorkFrameCodec.MaximumContributors);

        /// <summary>The removals the host is running now, for its periodic state broadcast.</summary>
        internal List<long> DismantleActiveUids()
        {
            var uids = new List<long>();
            foreach (long uid in dismantleSum.Uids) uids.Add(uid);
            return uids;
        }

        /// <summary>
        /// The host's completion, once the summed progress reaches the craft's end. The native craft finish drops the output
        /// once as host ground drops, and the native ProcessRemove destroys the object (the one destroy notice).
        /// </summary>
        internal void FinishDismantleOnHost(WorldGameObject target)
        {
            if (!IsHost || target == null || target.is_removed) return;
            CraftComponent craft = target.components?.craft;
            if (craft == null || !craft.is_crafting) return;
            // The object is the other party, so no player energy is spent and the craft's own finish runs.
            craft.DoAction(target, 0f, false);
            if (craft.is_crafting) return;
            dismantleSum.Untrack(target.unique_id);
            target.ProcessRemove();
            CoopMod.Logger.LogInfo($"{LogPrefix} Completed timed removal uid={target.unique_id} on the host");
        }

        /// <summary>The Harmony gate for BuildModeLogics.ProcessRemovingCraft: false when a member's work is handled here.</summary>
        internal static bool MayRunNativeRemovingCraft(WorldGameObject wgo, float deltaTime)
        {
            if (wgo == null) return true;
            SpawnSync sync = Instance;
            if (sync == null || !sync.IsSyncEnabled || !sync.IsOnline || sync.IsHost) return true;
            if (!WGOStateSync.IsAdmittedWorldObject(wgo) || !TimedRemovalRules.IsTimedDefinition(ReadRemoval(wgo))) return true;
            CombatSync.Instance?.TryMemberDismantleWork(wgo, deltaTime);
            return false;
        }
    }
}
