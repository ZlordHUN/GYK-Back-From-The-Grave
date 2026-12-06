using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// A bounded, read-only delivery backlog for one character against one exact
    /// committed head. It is a plan, not a reservation: planning grants no
    /// delivery authority, and the caller must still reserve each event through
    /// <see cref="DurableGrantDeliveryAdapter.TryDeliver"/> after resolving the
    /// live session, target and character revision.
    /// </summary>
    public sealed class DurableGrantLoadPlan
    {
        private readonly GrantEventRecord[] planned;
        private readonly byte[][] ledgerEventDigests;

        internal DurableGrantLoadPlan(CampaignRevisionReference expectedHead,
            ulong actorSteamId, uint ledgerLastOrdinal, int ledgerCount,
            int pendingCount, GrantEventRecord[] ownedPlanned,
            byte[][] ownedLedgerEventDigests)
        {
            ExpectedHead = expectedHead;
            ActorSteamId = actorSteamId;
            LedgerLastOrdinal = ledgerLastOrdinal;
            LedgerCount = ledgerCount;
            PendingCount = pendingCount;
            planned = ownedPlanned;
            ledgerEventDigests = ownedLedgerEventDigests;
        }

        /// <summary>The exact committed head the plan was derived from.</summary>
        public CampaignRevisionReference ExpectedHead { get; }

        public Guid CampaignId => ExpectedHead.CampaignId;
        public ulong ActorSteamId { get; }

        /// <summary>Ledger state evidence, so a replaced ledger is detectable.</summary>
        public uint LedgerLastOrdinal { get; }
        public int LedgerCount { get; }

        /// <summary>Every event the character still owes, before this attempt's cap.</summary>
        public int PendingCount { get; }

        public int PlannedCount => planned.Length;

        /// <summary>True when more events remain for a later attempt or load.</summary>
        public bool HasRemainder => PendingCount > planned.Length;

        public GrantEventRecord GetPlanned(int index)
        {
            if (index < 0 || index >= planned.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return planned[index];
        }

        /// <summary>
        /// Checks that the immutable ledger still has the exact event content
        /// this plan observed. Count and last ordinal alone are insufficient:
        /// a same-sized replacement can change reward meaning.
        /// </summary>
        internal bool IsBoundToLedger(GrantEventLedger ledger)
        {
            if (ledger == null || ledger.Count != ledgerEventDigests.Length ||
                ledger.LastOrdinal != LedgerLastOrdinal) return false;
            for (int i = 0; i < ledgerEventDigests.Length; i++)
            {
                GrantEventRecord current = ledger.GetEvent(i);
                if (current == null || !DurableOperationEncoding.BytesEqual(
                        ledgerEventDigests[i], current.GetEventDigest()))
                    return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Derives the ordered grant backlog a synchronized load may deliver to one
    /// character. The pending list is the exact ledger minus that character's
    /// receipts, so reconnect and return accrue every event produced while the
    /// character was away and an existing receipt is never planned again.
    /// <para>
    /// The plan is capped per attempt so a long absence cannot turn one load into
    /// an unbounded native loop; the caller repeats with a fresh plan after the
    /// receipts of the delivered events are committed. Nothing here mutates a
    /// ledger, writes a receipt, authenticates a session or applies a reward.
    /// </para>
    /// </summary>
    public static class DurableGrantLoadPlanner
    {
        public const int MaximumPerAttempt =
            CharacterGrantDeliveryReceipts.MaximumReceipts;

        /// <summary>
        /// Plans at most <paramref name="maximumPerAttempt"/> pending events in
        /// ledger order for the character owning <paramref name="receipts"/>.
        /// A ledger that does not belong to <paramref name="expectedHead"/>, a
        /// receipt set that does not revalidate against the ledger, or a cap
        /// outside `[1, MaximumPerAttempt]` is refused.
        /// </summary>
        public static bool TryPlan(GrantEventLedger ledger,
            CharacterGrantDeliveryReceipts receipts,
            CampaignRevisionReference expectedHead, int maximumPerAttempt,
            out DurableGrantLoadPlan plan, out DurableGrantFailure failure)
            => TryPlan(ledger, receipts, expectedHead, maximumPerAttempt, null,
                out plan, out failure);

        /// <summary>
        /// As the plain plan, but only an event <paramref name="isDue"/> accepts is
        /// planned for this attempt. An event that is not due is still owed: it is
        /// counted in <see cref="DurableGrantLoadPlan.PendingCount"/> and left for
        /// a later attempt, never skipped as delivered, so the plan reports a
        /// remainder. The predicate decides only whether the caller's world makes
        /// the event deliverable now (for instance, that the quest it records has
        /// succeeded in the loaded save); it must be pure, may be called more than
        /// once per event, and must not call back into a transaction. A predicate
        /// that throws makes the event not due.
        /// </summary>
        public static bool TryPlan(GrantEventLedger ledger,
            CharacterGrantDeliveryReceipts receipts,
            CampaignRevisionReference expectedHead, int maximumPerAttempt,
            Func<GrantEventRecord, bool> isDue,
            out DurableGrantLoadPlan plan, out DurableGrantFailure failure)
        {
            plan = null;
            failure = DurableGrantFailure.InvalidContainer;
            if (ledger == null || receipts == null || expectedHead == null)
                return false;

            failure = DurableGrantFailure.InvalidIdentity;
            if (expectedHead.CampaignId == Guid.Empty ||
                ledger.CampaignId != expectedHead.CampaignId)
                return false;

            failure = DurableGrantFailure.InvalidActor;
            if (receipts.ActorSteamId == 0UL) return false;

            failure = DurableGrantFailure.InvalidLimit;
            if (maximumPerAttempt < 1 || maximumPerAttempt > MaximumPerAttempt)
                return false;

            if (!DurableGrantDeliveryPolicy.TryRevalidateReceipts(receipts,
                    ledger, out failure))
                return false;

            var planned = new List<GrantEventRecord>(Math.Min(
                maximumPerAttempt, ledger.Count));
            var eventDigests = new byte[ledger.Count][];
            int pending = 0;
            for (int i = 0; i < ledger.Count; i++)
            {
                GrantEventRecord grant = ledger.GetEvent(i);
                if (grant == null)
                {
                    failure = DurableGrantFailure.InvalidContainer;
                    return false;
                }
                eventDigests[i] = grant.GetEventDigest();
                if (receipts.Contains(grant.OriginCampaignId, grant.EventId))
                    continue;
                pending++;
                if (planned.Count < maximumPerAttempt && IsDue(isDue, grant))
                    planned.Add(grant);
            }

            plan = new DurableGrantLoadPlan(expectedHead, receipts.ActorSteamId,
                ledger.LastOrdinal, ledger.Count, pending, planned.ToArray(),
                eventDigests);
            failure = DurableGrantFailure.None;
            return true;
        }

        private static bool IsDue(Func<GrantEventRecord, bool> isDue,
            GrantEventRecord grant)
        {
            if (isDue == null) return true;
            try { return isDue(grant); }
            catch (Exception) { return false; }
        }
    }
}
