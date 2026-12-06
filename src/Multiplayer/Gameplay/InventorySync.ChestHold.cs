using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Phase A SAVECUT: the host's chest deposit and starter-claim lane under the item hold. A deposit is decided
    /// by the host, and a starter claim grants items, so both wait while <see cref="SaveCutItemHold.IsHolding"/>
    /// or an earlier held frame waits. A withdrawal and every report stay unheld. A held frame has no deadline:
    /// the requester never gives up on a verdict and applies a late one, so a held frame is replayed whenever
    /// the hold ends, after the token, host-role, session and sender gates. A sender that fails a gate gets no
    /// frame at all.
    /// </summary>
    public partial class InventorySync
    {
        internal const string ChestMoveAskLane = "inventory.chest";
        internal const string ChestMoveQueueFullReason = "chest move queue full";
        internal const string ChestMoveFaultReason = "held request could not be applied";
        internal const string ChestMovesPausedReason =
            "Chest moves are paused while the save is written.";

        // One admitted, undecided chest frame. The lease is kept for its roots and its sender; it is committed
        // again at replay, because its own incarnation ends when the arriving frame returns.
        private sealed class HeldChestMove
        {
            internal OperationV3Lease Lease;
            internal CSteamID Sender;
            internal InventoryOperationV3Codec.ChestMoveRequest Request;
            internal InventoryOperationV3Codec.NestedChestDepositRequest NestedWitness;
            internal ChestResultTargetPin TargetPin;
            internal bool Starter;
            internal string Key;
        }

        private sealed class HeldChestTally
        {
            internal int Held, Applied, Stale, Refused, Duplicate, Dropped, Faulted;
        }

        private readonly SaveCutHeldQueue<HeldChestMove> heldChests = new SaveCutHeldQueue<HeldChestMove>();
        private readonly HashSet<string> heldChestKeys = new HashSet<string>();
        private readonly HeldChestTally heldChestTally = new HeldChestTally();

        // The host's refusals of non-vacuous chest moves (a deposit or a withdrawal, not a starter claim that moved
        // nothing), per member and operation, that the member has not acknowledged yet (Phase A WP-14). An entry
        // leaves when the member's ChestMoveResultAck for that operation arrives on the same session. Otherwise it
        // expires after ChestMoveVerdictWaitSeconds, which is the fallback that predates the acknowledgement. Read
        // by the ask preparer; see PrepareChestMoveAsk.
        private sealed class OutstandingChestReject
        {
            internal ActorOperationSessionBinding Session;
            internal float RefusedAt;
        }

        private readonly Dictionary<ulong, Dictionary<uint, OutstandingChestReject>> outstandingChestRejects =
            new Dictionary<ulong, Dictionary<uint, OutstandingChestReject>>();

        // Token of the current hold session: an entry admitted under another token is stale and never applied.
        private object chestHoldCycle = new object();
        private SaveCutAskRegistration chestAskRegistration;
        private bool replayingHeldChestMove;

        /// <summary>Called when sync is enabled: a new token, and the chest ask preparer is registered.</summary>
        internal void ChestHoldEnabled()
        {
            chestHoldCycle = new object();
            chestAskRegistration = SaveCutItemHold.RegisterAskPreparer(ChestMoveAskLane, PrepareChestMoveAsk);
        }

        /// <summary>
        /// Called when sync is disabled (session end): the preparer is unregistered and every waiting frame is dropped
        /// with no answer. The requester's own reset rolls its pending move back.
        /// </summary>
        internal void ChestHoldDisabled()
        {
            SaveCutItemHold.UnregisterAskPreparer(ChestMoveAskLane, chestAskRegistration);
            chestAskRegistration = null;
            chestHoldCycle = new object();
            SaveCutHeldEntry<HeldChestMove>[] ended = heldChests.Clear();
            heldChestKeys.Clear();
            outstandingChestRejects.Clear();
            heldChestTally.Dropped += ended.Length;
            LogHeldChestTally("the end of the session");
        }

        /// <summary>A peer left: its waiting frames are dropped with no frame sent, since it has gone.</summary>
        internal void ChestMovesReleasedFor(ulong peer)
        {
            outstandingChestRejects.Remove(peer);
            SaveCutHeldEntry<HeldChestMove>[] forgotten = heldChests.ForgetSender(peer);
            for (int i = 0; i < forgotten.Length; i++)
                heldChestKeys.Remove(forgotten[i].Item.Key);
            heldChestTally.Dropped += forgotten.Length;
            LogHeldChestTally("a peer's release");
        }

        /// <summary>
        /// A host-local chest move (a host press has no frame to queue) is refused while the item hold is on or a
        /// held frame waits. Waiting frames replay before a new host move can start, so the replay's commit never
        /// invalidates a host-local move that started after the hold ended.
        /// </summary>
        internal bool ChestMoveBlockedForHost(bool hostRole) => hostRole && ChestMovesWaitNow;

        /// <summary>True while an admitted deposit or starter claim must wait: the item hold is on, or an earlier one waits.</summary>
        private bool ChestMovesWaitNow => SaveCutItemHold.IsHolding || heldChests.HasPending;

        /// <summary>
        /// Admitted and undecided: queues one frame (or drops a duplicate of a waiting one silently). Refuses it with
        /// the ordinary verdict when the queue is full. Nothing is decided or recorded here.
        /// </summary>
        private void HoldChestMove(OperationV3Lease lease, CSteamID sender,
            InventoryOperationV3Codec.ChestMoveRequest request, WorldGameObject chest,
            bool starterSource,
            InventoryOperationV3Codec.NestedChestDepositRequest nestedWitness = null,
            ChestResultTargetPin targetPin = null,
            Func<bool> targetCurrent = null)
        {
            string key = sender.m_SteamID + ":" + request.OperationId;
            if (heldChestKeys.Contains(key))
            {
                // The first verdict of this operation is still to come; a duplicate answer now would overtake it.
                heldChestTally.Duplicate++;
                return;
            }
            var held = new HeldChestMove
            {
                Lease = lease,
                Sender = sender,
                Request = request,
                NestedWitness = nestedWitness,
                TargetPin = targetPin,
                Starter = starterSource,
                Key = key
            };
            if (heldChests.TryEnqueue(sender.m_SteamID, chestHoldCycle, held, out SaveCutHeldRefusal _))
            {
                heldChestKeys.Add(key);
                heldChestTally.Held++;
                return;
            }
            heldChestTally.Refused++;
            long uniqueId = chest?.unique_id ?? request.UniqueId;
            chestRevisions.TryGetValue(uniqueId, out uint revision);
            bool leaseCurrent = IsOperationV3LeasePassiveCurrent(lease);
            bool pinCurrent = targetPin != null &&
                IsChestResultTargetPinCurrent(targetPin, resultHasEntry: false);
            bool continuationCurrent = targetCurrent != null &&
                IsCurrentOrUnscoped(targetCurrent);
            if (!leaseCurrent || !pinCurrent || !continuationCurrent)
                return;
            NoteChestRejectVerdict(sender, starterSource, request.OperationId, lease);
            BroadcastChestMoveResult(sender, request.OperationId, false, revision,
                ChestMoveQueueFullReason, chest, lease, targetCurrent, targetPin);
        }

        /// <summary>Replays what waits, oldest first, once the hold is off and no host-local chest move is in flight.</summary>
        private void DrainHeldChestMoves()
        {
            if (!heldChests.HasPending || SaveCutItemHold.IsHolding || chestMoveCaptureDepth > 0)
                return;
            heldChests.Drain(ApplyHeldChestMove, chestHoldCycle, StaleHeldChestMove, HandBackHeldChestMove,
                () => SaveCutItemHold.IsHolding || chestMoveCaptureDepth > 0);
            LogHeldChestTally("the item hold's release");
        }

        // Gates, in order: token (the queue did this), host role and session roots, sender present, then commit
        // and the lease's own currency, and only then the decision. A failed gate sends nothing.
        private void ApplyHeldChestMove(SaveCutHeldEntry<HeldChestMove> entry)
        {
            HeldChestMove held = entry.Item;
            ForgetHeldChestKey(held);
            OperationV3Lease lease = held.Lease;
            if (!RebaseHeldChestLease(lease))
            {
                heldChestTally.Dropped++;
                return;
            }
            if (!CommitOperationV3Lease(lease) || !IsOperationV3LeaseCurrent(lease))
            {
                heldChestTally.Dropped++;
                EndInventoryOperationV3Lease(lease);
                return;
            }

            replayingHeldChestMove = true;
            try
            {
                HandleChestMoveRequest(
                    held.Sender, held.Request, lease, held.NestedWitness,
                    held.TargetPin);
            }
            finally
            {
                replayingHeldChestMove = false;
                EndInventoryOperationV3Lease(lease);
            }
            heldChestTally.Applied++;
        }

        // Its token is not the current hold session: never applied, never answered.
        private void StaleHeldChestMove(SaveCutHeldEntry<HeldChestMove> entry)
        {
            ForgetHeldChestKey(entry.Item);
            heldChestTally.Stale++;
        }

        // A replay that threw. If the operation may already have mutated the chest, nothing is sent, because a
        // refusal could duplicate the item. Otherwise the ordinary refusal answers it once.
        private void HandBackHeldChestMove(SaveCutHeldEntry<HeldChestMove> entry, Exception fault)
        {
            HeldChestMove held = entry.Item;
            ForgetHeldChestKey(held);
            heldChestTally.Faulted++;
            if (uncertainChestOperations.Contains(held.Key))
                return;
            OperationV3Lease lease = held.Lease;
            if (!RebaseHeldChestLease(lease) || !CommitOperationV3Lease(lease))
            {
                heldChestTally.Dropped++;
                return;
            }
            try
            {
                long uniqueId = held.Request.UniqueId;
                chestRevisions.TryGetValue(uniqueId, out uint revision);
                NoteChestRejectVerdict(held.Sender, held.Starter, held.Request.OperationId, lease);
                BroadcastChestMoveResult(held.Sender, held.Request.OperationId, false, revision,
                    ChestMoveFaultReason, null, lease, null);
            }
            finally
            {
                EndInventoryOperationV3Lease(lease);
            }
        }

        // The lease was captured behind an earlier commit. Another frame committing meanwhile is no reason to drop this one:
        // the decision re-reads every chest target, and the session token already fences a new session. So the held
        // lease is rebased onto the current incarnation only after its roots, its session and its sender still hold.
        private bool RebaseHeldChestLease(OperationV3Lease lease)
        {
            if (lease == null || !lease.LocalIsHost || lease.Session == null ||
                lease.Session.Role != ActorOperationSessionRole.Host ||
                !IsOperationV3ReferencesCurrent(lease) || !HeldChestSenderPresent(lease))
                return false;
            lease.PriorIncarnation = latestInventoryOperationV3Incarnation;
            return true;
        }

        private bool HeldChestSenderPresent(OperationV3Lease lease)
        {
            try
            {
                return lease.Transport != null && lease.Lobby != null && lease.Online != null &&
                    lease.Transport.IsCurrentLobbyMember(lease.Sender) &&
                    lease.Lobby.IsPeerCompatibilityValidated(lease.Sender) &&
                    lease.Lobby.HasCompletedHostPeerAdmission(lease.Sender) &&
                    lease.Online.IsRemotePlayer(lease.Sender);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void ForgetHeldChestKey(HeldChestMove held)
        {
            if (held != null && held.Key != null)
                heldChestKeys.Remove(held.Key);
        }

        // Records a non-vacuous refusal until the member acknowledges it. A starter source's refusal moved nothing on
        // the member, so it is not recorded.
        private void NoteChestRejectVerdict(CSteamID sender, bool starterSource, uint operationId,
            OperationV3Lease lease)
        {
            if (starterSource || sender == CSteamID.Nil)
                return;
            float now = Time.realtimeSinceStartup;
            if (!outstandingChestRejects.TryGetValue(sender.m_SteamID, out var rejects))
            {
                rejects = new Dictionary<uint, OutstandingChestReject>();
                outstandingChestRejects[sender.m_SteamID] = rejects;
            }
            rejects[operationId] = new OutstandingChestReject { Session = lease?.Session, RefusedAt = now };
        }

        // Drops the member's refusals that have run past the fallback window, and forgets the member when none is left.
        private void PruneChestRejectsOf(ulong memberSteamId, float now)
        {
            if (!outstandingChestRejects.TryGetValue(memberSteamId, out var rejects))
                return;
            var expired = new List<uint>();
            foreach (KeyValuePair<uint, OutstandingChestReject> pair in rejects)
                if (now - pair.Value.RefusedAt >= ChestMoveVerdictWaitSeconds)
                    expired.Add(pair.Key);
            for (int i = 0; i < expired.Count; i++)
                rejects.Remove(expired[i]);
            if (rejects.Count == 0)
                outstandingChestRejects.Remove(memberSteamId);
        }

        /// <summary>
        /// The member's acknowledgement that it applied the host's refusal of one operation. It clears that refusal only
        /// when the operation is recorded for this member and this lease's session. Anything else is ignored: an unknown
        /// or duplicate operation, another member's, and a stale session. A refusal that is not acknowledged stays until
        /// its fallback window passes.
        /// </summary>
        internal void ClearChestRejectOnAck(CSteamID sender, uint operationId, OperationV3Lease lease)
        {
            if (sender == CSteamID.Nil || lease == null)
                return;
            if (!outstandingChestRejects.TryGetValue(sender.m_SteamID, out var rejects) ||
                !rejects.TryGetValue(operationId, out OutstandingChestReject recorded))
                return;
            if (recorded.Session == null || !ReferenceEquals(recorded.Session, lease.Session))
            {
                CoopMod.Logger.LogWarning($"[InventorySync] Ignored a chest move acknowledgement for operation " +
                    $"{operationId} from {sender.m_SteamID}: its session is not the session that was refused.");
                return;
            }
            rejects.Remove(operationId);
            if (rejects.Count == 0)
                outstandingChestRejects.Remove(sender.m_SteamID);
        }

        /// <summary>
        /// True while this client's own chest move keeps items out of the save: a move waiting for the host's verdict,
        /// a rejected move whose reversal has not completed, or a quarantined move in this game session. A starter
        /// source moves nothing before its verdict, so it never holds. Only the current session counts: each reset or
        /// shutdown replaces the capture incarnation, so a leftover entry from an earlier session never holds a later one.
        /// </summary>
        private bool HoldsSaveForChestMove(out string refusal)
        {
            refusal = null;
            foreach (ChestMoveCapture pending in pendingChestMoves.Values)
            {
                if (pending == null || pending.LocalAuthority?.Session?.Role != ActorOperationSessionRole.Client ||
                    !ReferenceEquals(pending.CaptureResetIncarnation, chestMoveCaptureResetIncarnation) ||
                    IsVacuousPendingChestMove(pending))
                    continue;
                if (pending.RequestQuarantined ||
                    (pending.VerdictReceived && !pending.VerdictAccepted &&
                     !pending.ResultRollbackApplied))
                {
                    refusal = "a chest move's items are held in memory until this session ends";
                    return true;
                }
                if (!pending.VerdictReceived)
                {
                    refusal = "a chest move is waiting for the host's verdict";
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// The member's ask preparation for chest moves, next to the trade one. It only reads state. Passes when no
        /// sync is installed or none of this player's chest moves is held.
        /// </summary>
        internal static bool TryPrepareLocalChestMoveSaveAsk(out string refusal)
        {
            refusal = null;
            InventorySync sync = Instance;
            return sync == null || !sync.HoldsSaveForChestMove(out refusal);
        }

        /// <summary>
        /// The chest ask preparer. It mutates nothing and refuses a member in two cases only:
        /// (a) a queued deposit of that member is waiting. The member's client has already moved the item out of
        /// its inventory (native first, Gameplay/InventorySync.OperationV3LocalProducers.cs), and the member's
        /// captured record (TrySendPersonalInventoryCheckpoint) serializes the live inventory, so the item would be
        /// in neither record. A waiting starter claim does not block, because its client moves nothing before the
        /// verdict. A waiting withdrawal does not block either: it is a report, not held.
        /// (b) A non-vacuous refusal reached that member less than ChestMoveVerdictWaitSeconds ago. This is a
        /// heuristic bound, not an acknowledgement: the wire has none, so a reject delayed beyond that window can
        /// still move the member's items after the ask.
        /// Residual: a deposit that crosses the ask on the wire reaches the host after the member's ask was
        /// prepared. It is not visible here and is not refused.
        /// </summary>
        private bool PrepareChestMoveAsk(ulong memberSteamId, out string refusal, out SaveAskBlock block)
        {
            refusal = null;
            block = SaveAskBlock.None;
            if (heldChests.CountMatching(memberSteamId, held => !held.Starter) > 0)
            {
                refusal = "a chest deposit of this member is waiting for the host";
                block = SaveAskBlock.ChestMoveWaiting;
                return false;
            }
            PruneChestRejectsOf(memberSteamId, Time.realtimeSinceStartup);
            if (outstandingChestRejects.TryGetValue(memberSteamId, out var rejects) && rejects.Count > 0)
            {
                refusal = "a chest move of this member was refused a moment ago";
                block = SaveAskBlock.ChestMoveWaiting;
                return false;
            }
            return true;
        }

        private void LogHeldChestTally(string when)
        {
            HeldChestTally t = heldChestTally;
            if (t.Held == 0 && t.Applied == 0 && t.Stale == 0 && t.Refused == 0 &&
                t.Duplicate == 0 && t.Dropped == 0 && t.Faulted == 0)
                return;
            CoopMod.Logger.LogInfo($"[InventorySync] Held chest moves at {when}: held {t.Held}, " +
                $"replayed {t.Applied}, stale {t.Stale}, refused {t.Refused}, duplicate {t.Duplicate}, " +
                $"dropped {t.Dropped}, faulted {t.Faulted}.");
            t.Held = t.Applied = t.Stale = t.Refused = t.Duplicate = t.Dropped = t.Faulted = 0;
        }
    }
}
