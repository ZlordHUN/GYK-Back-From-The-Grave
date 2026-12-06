using System;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The aggregate result of one bounded backlog attempt. It is evidence of
    /// which events reached the delivery adapter and how far the attempt got, not
    /// proof that a delivered event was persisted: only the returned receipts,
    /// committed in the same character revision as the native mutation, do that.
    /// </summary>
    public sealed class DurableGrantBacklogOutcome
    {
        internal DurableGrantBacklogOutcome(DurableGrantLoadPlan plan,
            CharacterGrantDeliveryReceipts receipts, int attempted, int delivered,
            int alreadyDelivered, bool stopped,
            DurableGrantDeliveryOutcome lastOutcome)
        {
            Plan = plan;
            Receipts = receipts;
            Attempted = attempted;
            Delivered = delivered;
            AlreadyDelivered = alreadyDelivered;
            Stopped = stopped;
            LastOutcome = lastOutcome;
        }

        public DurableGrantLoadPlan Plan { get; }
        public CharacterGrantDeliveryReceipts Receipts { get; }
        public int Attempted { get; }
        public int Delivered { get; }
        public int AlreadyDelivered { get; }

        /// <summary>True when the attempt ended before the plan was exhausted.</summary>
        public bool Stopped { get; }

        public DurableGrantDeliveryOutcome LastOutcome { get; }

        /// <summary>
        /// Events the plan still owed after this attempt, including any the plan
        /// itself left for a later attempt.
        /// </summary>
        public int RemainingCount
        {
            get
            {
                int remaining = Plan.PendingCount - Delivered - AlreadyDelivered;
                return remaining < 0 ? 0 : remaining;
            }
        }
    }

    /// <summary>
    /// Walks one bounded <see cref="DurableGrantLoadPlan"/> through
    /// <see cref="DurableGrantDeliveryAdapter"/>, reusing one reservation set and
    /// carrying the committed receipts forward between events.
    /// <para>
    /// The attempt stops at the first event that was not delivered so an
    /// uncertain native application, an in-flight reservation, a lost fence or a
    /// failed receipt commit cannot be skipped over. A later attempt or load
    /// resumes from the updated receipts. The driver never resolves a live
    /// session, campaign head or character revision itself; the caller must
    /// supply those, and must publish every returned receipt together with its
    /// native mutation.
    /// </para>
    /// </summary>
    public static class DurableGrantBacklogDelivery
    {
        /// <summary>
        /// Attempts every event the plan includes, in plan order. Returns false
        /// only for invalid inputs, an adapter contract violation or a plan whose
        /// events no longer match the supplied ledger. A well-formed refusal or
        /// stop returns true with a typed outcome. A nested attempt returns a
        /// stopped outcome before any fence callback.
        /// </summary>
        public static bool TryDeliver(DurableGrantLoadPlan plan,
            GrantEventLedger ledger, CharacterGrantDeliveryReceipts receipts,
            DurableGrantReservationSet reservations, ulong authenticatedActor,
            Func<bool> isCurrent, Func<string, int, bool> applyNativeReward,
            Func<ulong> readResultingCharacterRevision,
            out DurableGrantBacklogOutcome outcome,
            out DurableGrantFailure failure)
            => TryDeliverEvents(plan, ledger, receipts, reservations,
                authenticatedActor, isCurrent,
                applyNativeReward == null
                    ? (Func<GrantEventRecord, string, int, bool>)null
                    : (grant, itemId, count) => applyNativeReward(itemId, count),
                readResultingCharacterRevision, out outcome, out failure);

        /// <summary>
        /// As <see cref="TryDeliver"/>, with the native application told which
        /// event it is delivering, so a caller can bind the application to the
        /// event's own identity (for instance the receipt a legacy profile already
        /// holds for it). The event is the plan's own, already proven to be the
        /// ledger's obligation by digest.
        /// </summary>
        internal static bool TryDeliverEvents(DurableGrantLoadPlan plan,
            GrantEventLedger ledger, CharacterGrantDeliveryReceipts receipts,
            DurableGrantReservationSet reservations, ulong authenticatedActor,
            Func<bool> isCurrent,
            Func<GrantEventRecord, string, int, bool> applyNativeReward,
            Func<ulong> readResultingCharacterRevision,
            out DurableGrantBacklogOutcome outcome,
            out DurableGrantFailure failure)
        {
            outcome = null;
            failure = DurableGrantFailure.InvalidContainer;
            if (plan == null || ledger == null || receipts == null ||
                reservations == null || isCurrent == null ||
                applyNativeReward == null ||
                readResultingCharacterRevision == null)
                return false;

            failure = DurableGrantFailure.InvalidActor;
            if (authenticatedActor == 0UL ||
                plan.ActorSteamId != authenticatedActor ||
                receipts.ActorSteamId != authenticatedActor)
                return false;

            failure = DurableGrantFailure.InvalidIdentity;
            if (plan.CampaignId == Guid.Empty ||
                plan.CampaignId != ledger.CampaignId)
                return false;

            // The plan must still describe the ledger it was derived from.
            failure = DurableGrantFailure.InvalidContainer;
            if (plan.LedgerLastOrdinal != ledger.LastOrdinal ||
                plan.LedgerCount != ledger.Count)
                return false;
            failure = DurableGrantFailure.EventDigestMismatch;
            if (!plan.IsBoundToLedger(ledger)) return false;

            if (!GrantDeliveryAttemptGuard.TryClaim(out object token))
            {
                outcome = new DurableGrantBacklogOutcome(plan, receipts, 0, 0, 0,
                    true, DurableGrantDeliveryOutcome.Refused);
                failure = DurableGrantFailure.None;
                return true;
            }
            if (!reservations.TryEnterDeliveryAttempt(out object reservationOwner))
            {
                GrantDeliveryAttemptGuard.Release(token);
                outcome = new DurableGrantBacklogOutcome(plan, receipts, 0, 0, 0,
                    true, DurableGrantDeliveryOutcome.Refused);
                failure = DurableGrantFailure.None;
                return true;
            }
            try
            {
                int attempted = 0;
                int delivered = 0;
                int alreadyDelivered = 0;
                DurableGrantDeliveryOutcome lastOutcome =
                    DurableGrantDeliveryOutcome.AlreadyDelivered;
                for (int i = 0; i < plan.PlannedCount; i++)
                {
                    if (!IsCurrent(isCurrent))
                    {
                        failure = DurableGrantFailure.None;
                        outcome = new DurableGrantBacklogOutcome(plan, receipts,
                            attempted, delivered, alreadyDelivered, true,
                            DurableGrantDeliveryOutcome.Refused);
                        return true;
                    }

                    attempted++;
                    GrantEventRecord planned = plan.GetPlanned(i);
                    if (!DurableGrantDeliveryAdapter.TryDeliverOwned(token,
                            reservationOwner,
                            planned, ledger, receipts, reservations,
                            authenticatedActor, isCurrent,
                            (itemId, count) => applyNativeReward(planned, itemId, count),
                            readResultingCharacterRevision,
                            out CharacterGrantDeliveryReceipts next,
                            out DurableGrantDeliveryOutcome stepOutcome,
                            out DurableGrantFailure stepFailure))
                    {
                        failure = stepFailure;
                        outcome = null;
                        return false;
                    }

                    switch (stepOutcome)
                    {
                        case DurableGrantDeliveryOutcome.Delivered:
                            receipts = next;
                            delivered++;
                            lastOutcome = stepOutcome;
                            continue;
                        case DurableGrantDeliveryOutcome.AlreadyDelivered:
                            receipts = next;
                            alreadyDelivered++;
                            lastOutcome = stepOutcome;
                            continue;
                        case DurableGrantDeliveryOutcome.Refused:
                            failure = stepFailure;
                            outcome = new DurableGrantBacklogOutcome(plan, receipts,
                                attempted, delivered, alreadyDelivered, true,
                                stepOutcome);
                            return true;
                        case DurableGrantDeliveryOutcome.CommitFailed:
                        case DurableGrantDeliveryOutcome.OutcomeUncertain:
                            failure = stepFailure;
                            outcome = new DurableGrantBacklogOutcome(plan, receipts,
                                attempted, delivered, alreadyDelivered, true,
                                stepOutcome);
                            return true;
                        default:
                            failure = DurableGrantFailure.InvalidContainer;
                            outcome = null;
                            return false;
                    }
                }

                failure = DurableGrantFailure.None;
                outcome = new DurableGrantBacklogOutcome(plan, receipts, attempted,
                    delivered, alreadyDelivered, false, lastOutcome);
                return true;
            }
            finally
            {
                reservations.ExitDeliveryAttempt(reservationOwner);
                GrantDeliveryAttemptGuard.Release(token);
            }
        }

        private static bool IsCurrent(Func<bool> isCurrent)
        {
            try { return isCurrent(); }
            catch (Exception) { return false; }
        }
    }
}
