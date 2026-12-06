using System;
using System.Collections.Generic;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Phase A SAVECUT: the host's personal-use approval lane under the item hold (ask lane "inventory.personal").
    /// A member's use is decided by the host, so while <see cref="SaveCutItemHold.IsHolding"/> or an earlier held
    /// request waits, the admitted request is queued after the retained-receipt answers and before any decision or
    /// record. It is replayed once the hold is off, through the same handler, after the token, host-role, session
    /// and sender gates. A requester never gives up on its verdict (it keeps the use pending and applies a late
    /// accepted decision), so a held request has no deadline. The member's client applies the use only after the
    /// verdict (host-first), so the ask preparer does not refuse a member with a queued request. Checkpoints,
    /// acks, decisions and retained-receipt replays are reports or answers from a record and are never held.
    /// The host's own consumable use is blocked, not queued, while the hold is on or a request waits.
    /// </summary>
    public partial class InventorySync
    {
        internal const string PersonalUseAskLane = "inventory.personal";
        internal const string PersonalUseQueueFullReason = "personal-use queue full";
        internal const string PersonalUseFaultReason = "held request could not be applied";
        internal const string PersonalUsePausedReason = "Item use is paused while the save is written.";

        // One admitted, undecided personal-use request. The lease is kept for its roots and its sender; it is
        // committed again at replay, because its own incarnation ends when the arriving frame returns.
        private sealed class HeldPersonalUse
        {
            internal OperationV3Lease Lease;
            internal CSteamID Sender;
            internal InventoryOperationV3Codec.PersonalUseRequest Request;
            internal string Key;
        }

        private sealed class HeldPersonalTally
        {
            internal int Held, Applied, Stale, Refused, Duplicate, Dropped, Faulted;
        }

        private readonly SaveCutHeldQueue<HeldPersonalUse> heldPersonals = new SaveCutHeldQueue<HeldPersonalUse>();
        private readonly HashSet<string> heldPersonalKeys = new HashSet<string>();
        private readonly HeldPersonalTally heldPersonalTally = new HeldPersonalTally();

        // Token of the current hold session: an entry admitted under another token is stale and never applied.
        private object personalHoldCycle = new object();
        private SaveCutAskRegistration personalAskRegistration;
        private bool replayingHeldPersonalUse;

        /// <summary>Called when sync is enabled: a new token, and the personal-use ask preparer is registered.</summary>
        internal void PersonalHoldEnabled()
        {
            personalHoldCycle = new object();
            personalAskRegistration = SaveCutItemHold.RegisterAskPreparer(PersonalUseAskLane, PreparePersonalUseAsk);
        }

        /// <summary>
        /// Called when sync is disabled (session end): the preparer is unregistered and every waiting request is
        /// dropped with no answer. The requester's own reset rolls its pending use back.
        /// </summary>
        internal void PersonalHoldDisabled()
        {
            SaveCutItemHold.UnregisterAskPreparer(PersonalUseAskLane, personalAskRegistration);
            personalAskRegistration = null;
            personalHoldCycle = new object();
            SaveCutHeldEntry<HeldPersonalUse>[] ended = heldPersonals.Clear();
            heldPersonalKeys.Clear();
            heldPersonalTally.Dropped += ended.Length;
            LogHeldPersonalTally("the end of the session");
        }

        /// <summary>A peer left: its waiting requests are dropped with no frame sent, since it has gone.</summary>
        internal void PersonalUseReleasedFor(ulong peer)
        {
            SaveCutHeldEntry<HeldPersonalUse>[] forgotten = heldPersonals.ForgetSender(peer);
            for (int i = 0; i < forgotten.Length; i++)
                heldPersonalKeys.Remove(forgotten[i].Item.Key);
            heldPersonalTally.Dropped += forgotten.Length;
            LogHeldPersonalTally("a peer's release");
        }

        /// <summary>
        /// True while the host's own consumable use must be blocked: the item hold is on, or a held request waits.
        /// The host's own use has no requester to answer it, so it is refused rather than queued. Held requests replay
        /// before a new host-local use can start, so the replay never invalidates one.
        /// </summary>
        internal bool PersonalUseHostLocalBlocked() => PersonalUsesWaitNow;

        /// <summary>True while an admitted request must wait: the item hold is on, or an earlier one waits.</summary>
        private bool PersonalUsesWaitNow => SaveCutItemHold.IsHolding || heldPersonals.HasPending;

        /// <summary>
        /// Admitted and undecided: queues one request (a duplicate of a waiting one is dropped silently). A request that
        /// does not fit is refused with the ordinary verdict and is not recorded, so a later retry is admitted again.
        /// </summary>
        private void HoldPersonalUse(OperationV3Lease lease, CSteamID sender,
            InventoryOperationV3Codec.PersonalUseRequest request)
        {
            string key = sender.m_SteamID + ":" + request.OperationId;
            if (heldPersonalKeys.Contains(key))
            {
                heldPersonalTally.Duplicate++;
                return;
            }
            var held = new HeldPersonalUse
            {
                Lease = lease,
                Sender = sender,
                Request = request,
                Key = key
            };
            if (heldPersonals.TryEnqueue(sender.m_SteamID, personalHoldCycle, held, out SaveCutHeldRefusal _))
            {
                heldPersonalKeys.Add(key);
                heldPersonalTally.Held++;
                return;
            }
            heldPersonalTally.Refused++;
            SendPersonalUseDecision(sender, request.OperationId, request.CheckpointRevision, false,
                PersonalUseQueueFullReason, lease,
                () => IsPersonalOperationLeasePassiveCurrent(lease, sender, PersonalUseRequest, localIsHost: true));
        }

        /// <summary>
        /// Replays what waits, oldest first, once the hold is off. Chest moves drain before this in the same tick
        /// (SnapshotSend.cs). No counter guards this drain: it runs only from Update, and no code path calls Update
        /// re-entrantly, while a host-local use runs synchronously inside its own prefix.
        /// </summary>
        private void DrainHeldPersonalUses()
        {
            if (!heldPersonals.HasPending || SaveCutItemHold.IsHolding)
                return;
            heldPersonals.Drain(ApplyHeldPersonalUse, personalHoldCycle, StaleHeldPersonalUse,
                HandBackHeldPersonalUse, () => SaveCutItemHold.IsHolding);
            LogHeldPersonalTally("the item hold's release");
        }

        // Gates, in order: token (the queue did this), host role and session roots, sender present, then commit
        // and the lease's own currency, and only then the decision. A failed gate sends nothing.
        private void ApplyHeldPersonalUse(SaveCutHeldEntry<HeldPersonalUse> entry)
        {
            HeldPersonalUse held = entry.Item;
            ForgetHeldPersonalKey(held);
            OperationV3Lease lease = held.Lease;
            if (!RebaseHeldChestLease(lease))
            {
                heldPersonalTally.Dropped++;
                return;
            }
            if (!CommitOperationV3Lease(lease) || !IsOperationV3LeaseCurrent(lease))
            {
                heldPersonalTally.Dropped++;
                EndInventoryOperationV3Lease(lease);
                return;
            }

            replayingHeldPersonalUse = true;
            try
            {
                HandlePersonalUseRequest(held.Sender, held.Request, lease);
            }
            finally
            {
                replayingHeldPersonalUse = false;
                EndInventoryOperationV3Lease(lease);
            }
            heldPersonalTally.Applied++;
        }

        // Its token is not the current hold session: never applied, never answered.
        private void StaleHeldPersonalUse(SaveCutHeldEntry<HeldPersonalUse> entry)
        {
            ForgetHeldPersonalKey(entry.Item);
            heldPersonalTally.Stale++;
        }

        // A replay that threw. If the decision's receipt was already committed, nothing is sent: the retained receipt
        // answers the requester's next retry. Otherwise the ordinary refusal answers once, without a receipt.
        private void HandBackHeldPersonalUse(SaveCutHeldEntry<HeldPersonalUse> entry, Exception fault)
        {
            HeldPersonalUse held = entry.Item;
            ForgetHeldPersonalKey(held);
            heldPersonalTally.Faulted++;
            if (personalUseDecisionReceipts.ContainsKey(
                    PersonalUseDecisionReceiptKey(held.Sender.m_SteamID, held.Request.OperationId)))
                return;
            OperationV3Lease lease = held.Lease;
            if (!RebaseHeldChestLease(lease) || !CommitOperationV3Lease(lease))
            {
                heldPersonalTally.Dropped++;
                return;
            }
            try
            {
                SendPersonalUseDecision(held.Sender, held.Request.OperationId, held.Request.CheckpointRevision,
                    false, PersonalUseFaultReason, lease,
                    () => IsPersonalOperationLeasePassiveCurrent(lease, held.Sender, PersonalUseRequest, localIsHost: true));
            }
            finally
            {
                EndInventoryOperationV3Lease(lease);
            }
        }

        private void ForgetHeldPersonalKey(HeldPersonalUse held)
        {
            if (held != null && held.Key != null)
                heldPersonalKeys.Remove(held.Key);
        }

        /// <summary>
        /// The personal-use ask preparer. It mutates nothing. It refuses a member only while an unreconciled reservation
        /// of that member exists and its window has not passed. That window (PersonalUseTimeoutSeconds, from the accept)
        /// is a heuristic bound, not an acknowledgement: the wire has none. So a use whose checkpoint still has not
        /// reconciled after the window is no longer refused, and a late reconciliation can then follow the ask (residual).
        /// It never refuses for a queued request (host-first: the member's item is still in its inventory) or for a
        /// rejected decision (no reservation is recorded).
        /// </summary>
        private bool PreparePersonalUseAsk(ulong memberSteamId, out string refusal, out SaveAskBlock block)
        {
            refusal = null;
            block = SaveAskBlock.None;
            if (personalUseReservations.TryGetValue(memberSteamId, out PersonalUseReservation reservation) &&
                Time.realtimeSinceStartup < reservation.ExpiresAt)
            {
                refusal = "a personal item use of this member is still being reconciled";
                block = SaveAskBlock.PersonalUseWaiting;
                return false;
            }
            return true;
        }

        private void LogHeldPersonalTally(string when)
        {
            HeldPersonalTally t = heldPersonalTally;
            if (t.Held == 0 && t.Applied == 0 && t.Stale == 0 && t.Refused == 0 &&
                t.Duplicate == 0 && t.Dropped == 0 && t.Faulted == 0)
                return;
            CoopMod.Logger.LogInfo($"[InventorySync] Held personal item uses at {when}: held {t.Held}, " +
                $"replayed {t.Applied}, stale {t.Stale}, refused {t.Refused}, duplicate {t.Duplicate}, " +
                $"dropped {t.Dropped}, faulted {t.Faulted}.");
            t.Held = t.Applied = t.Stale = t.Refused = t.Duplicate = t.Dropped = t.Faulted = 0;
        }
    }
}
