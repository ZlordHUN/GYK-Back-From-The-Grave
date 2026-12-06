using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>Stable reasons a revision transaction or its record framing refused.</summary>
    public enum DurableGrantRevisionFailure
    {
        None,
        InvalidContainer,
        InvalidActor,
        InvalidHead,
        InvalidRevision,
        InvalidSession,
        InvalidReceipts,
        LedgerNotExtension,
        Busy,

        /// <summary>
        /// Reserved. Capture no longer refuses an unresolved delivery (see
        /// <see cref="DurableGrantRevisionTransaction.TryCapture"/>); the value stays so
        /// a caller built against the earlier contract still compiles.
        /// </summary>
        UncertainDelivery,
        FenceLost,
        BodyUnavailable,
        UnsupportedRecord,
        ProjectionsPresent,
        ParentMismatch,
        SnapshotMismatch,
        EncodeFailed
    }

    /// <summary>
    /// The atomic pair of one character revision: the personal mutation as the
    /// profile body captured after it, and the receipts that prove it, taken at
    /// one instant with no delivery in flight. Both belong in one record at
    /// <see cref="TargetCharacterRevision"/>; neither is meaningful alone.
    /// </summary>
    public sealed class DurableGrantRevisionSnapshot
    {
        private readonly byte[] profileBody;
        private readonly GrantEventRecord[] delivered;
        private readonly ActorOperationKey[] operations;

        internal DurableGrantRevisionSnapshot(ulong actorSteamId,
            CampaignRevisionReference head, ulong baseCharacterRevision,
            GrantEventLedger ledger, CharacterGrantDeliveryReceipts receipts,
            byte[] ownedProfileBody, GrantEventRecord[] ownedDelivered,
            ActorOperationKey[] ownedOperations, int unresolvedDeliveryCount = 0)
        {
            ActorSteamId = actorSteamId;
            Head = head;
            BaseCharacterRevision = baseCharacterRevision;
            Ledger = ledger;
            Receipts = receipts;
            profileBody = ownedProfileBody;
            delivered = ownedDelivered;
            operations = ownedOperations;
            UnresolvedDeliveryCount = unresolvedDeliveryCount;
        }

        public ulong ActorSteamId { get; }

        /// <summary>The exact committed head the interval is based on.</summary>
        public CampaignRevisionReference Head { get; }

        /// <summary>The revision of the record the transaction was opened from.</summary>
        public ulong BaseCharacterRevision { get; }

        /// <summary>The revision of the one record that carries this pair: base plus one.</summary>
        public ulong TargetCharacterRevision => BaseCharacterRevision + 1UL;

        /// <summary>The ledger every receipt row was validated against.</summary>
        public GrantEventLedger Ledger { get; }

        /// <summary>The base receipts plus every delivery of this revision.</summary>
        public CharacterGrantDeliveryReceipts Receipts { get; }

        public int ProfileBodyLength => profileBody.Length;
        public byte[] GetProfileBody() => (byte[])profileBody.Clone();

        /// <summary>
        /// Deliveries whose native outcome was unresolved when the pair was taken.
        /// Their receipts are not in <see cref="Receipts"/>, so the events stay owed
        /// and a later session may deliver one again: a duplicate is accepted, a
        /// lost item is not.
        /// </summary>
        public int UnresolvedDeliveryCount { get; }

        /// <summary>Events delivered in this revision, in delivery order.</summary>
        public int DeliveredCount => delivered.Length;
        public GrantEventRecord GetDelivered(int index) => delivered[index];

        /// <summary>The seeded operation identity of the delivery at the same index.</summary>
        public ActorOperationKey GetDeliveredOperation(int index) => operations[index];
    }

    /// <summary>
    /// Every personal grant delivery to one character that lands in one
    /// character revision, driven through <see cref="DurableGrantDeliveryAdapter"/>
    /// and <see cref="DurableGrantBacklogDelivery"/>.
    /// <para>
    /// A character's record advances by one revision per checkpoint. The
    /// transaction is opened from the record the committed head holds (base
    /// revision N) and every receipt it commits names revision N + 1, the
    /// revision of the one record the next checkpoint carries. The personal
    /// mutation and its receipt are made durable together only by capturing the
    /// profile body and the receipts as one <see cref="DurableGrantRevisionSnapshot"/>
    /// and framing both into that record; no separate write of either exists.
    /// While that record is the character's only durable form between two
    /// checkpoints, a restart before it is stored loses the live mutation and
    /// the receipt together, so the event is still owed and is delivered once
    /// by the next transaction; a restart after it finds the receipt and
    /// delivers nothing. A separate profile write between checkpoints would
    /// break that and must not exist.
    /// </para>
    /// <para>
    /// An unresolved native outcome (a false or thrown native result, a lost
    /// fence or a failed receipt commit) keeps the adapter's reservation, so the
    /// transaction never re-applies that event in this session. It does not
    /// block a capture: the pair is taken without that event's receipt and
    /// <see cref="DurableGrantRevisionSnapshot.UnresolvedDeliveryCount"/> says
    /// how many were left out. The event stays owed, so a later session may
    /// deliver it again; a duplicate is accepted and a lost item is not. After
    /// the record is stored the transaction is replaced by one opened from it,
    /// which has no reservation. The caller owns the authority decisions: <c>authenticatedActor</c> and every
    /// <c>isCurrent</c> fence must prove the authenticated actor, the active
    /// session, the exact campaign and character heads, the native target and
    /// its ownership. One open transaction per actor and interval is the
    /// caller's invariant, as one reservation set per session and character is.
    /// A nested or concurrent call is refused before any callback.
    /// </para>
    /// </summary>
    public sealed class DurableGrantRevisionTransaction
    {
        private readonly object sync = new object();
        private readonly ulong actorSteamId;
        private readonly CampaignRevisionReference head;
        private readonly ulong baseRevision;
        private readonly DurableGrantReservationSet reservations;
        private readonly List<GrantEventRecord> delivered = new List<GrantEventRecord>();
        private GrantEventLedger ledger;
        private CharacterGrantDeliveryReceipts receipts;
        private bool busy;

        private DurableGrantRevisionTransaction(ulong actorSteamId,
            CampaignRevisionReference head, ulong baseRevision,
            GrantEventLedger ledger, CharacterGrantDeliveryReceipts receipts,
            DurableGrantReservationSet reservations)
        {
            this.actorSteamId = actorSteamId;
            this.head = head;
            this.baseRevision = baseRevision;
            this.ledger = ledger;
            this.receipts = receipts;
            this.reservations = reservations;
        }

        public ulong ActorSteamId => actorSteamId;
        public CampaignRevisionReference Head => head;
        public ulong BaseCharacterRevision => baseRevision;

        /// <summary>The revision every receipt of this transaction names.</summary>
        public ulong TargetCharacterRevision => baseRevision + 1UL;

        public ulong SessionEpoch => reservations.SessionEpoch;

        public GrantEventLedger Ledger
        {
            get { lock (sync) return ledger; }
        }

        /// <summary>The base receipts plus every delivery committed so far.</summary>
        public CharacterGrantDeliveryReceipts Receipts
        {
            get { lock (sync) return receipts; }
        }

        public int DeliveredCount
        {
            get { lock (sync) return delivered.Count; }
        }

        /// <summary>
        /// True while a reservation is outstanding: a delivery ended with an
        /// unresolved native outcome. Such a transaction refuses to capture.
        /// </summary>
        public bool HasUnresolvedDelivery
        {
            get { lock (sync) return reservations.Count != 0; }
        }

        /// <summary>
        /// Opens the transaction for one character from the receipts of the
        /// record the committed <paramref name="head"/> holds. The receipts must
        /// belong to the authenticated actor, revalidate against the ledger and
        /// not claim a revision past <paramref name="baseCharacterRevision"/>.
        /// A first-time entrant's seeded receipts (revision one) open at base
        /// revision one and owe only events produced after enrollment.
        /// </summary>
        public static bool TryOpen(ulong authenticatedActor,
            CampaignRevisionReference head, GrantEventLedger ledger,
            CharacterGrantDeliveryReceipts baseReceipts, ulong baseCharacterRevision,
            ulong sessionEpoch, out DurableGrantRevisionTransaction transaction,
            out DurableGrantRevisionFailure failure)
        {
            transaction = null;
            failure = DurableGrantRevisionFailure.InvalidContainer;
            if (head == null || ledger == null || baseReceipts == null) return false;
            failure = DurableGrantRevisionFailure.InvalidActor;
            if (authenticatedActor == 0UL ||
                baseReceipts.ActorSteamId != authenticatedActor) return false;
            failure = DurableGrantRevisionFailure.InvalidHead;
            if (head.CampaignId == Guid.Empty || ledger.CampaignId != head.CampaignId)
                return false;
            failure = DurableGrantRevisionFailure.InvalidRevision;
            if (baseCharacterRevision == 0UL || baseCharacterRevision == ulong.MaxValue)
                return false;
            failure = DurableGrantRevisionFailure.InvalidSession;
            if (!DurableGrantReservationSet.TryCreate(sessionEpoch,
                    out DurableGrantReservationSet reservations)) return false;

            failure = DurableGrantRevisionFailure.InvalidReceipts;
            for (int i = 0; i < baseReceipts.Count; i++)
                if (baseReceipts.GetReceipt(i).ResultingCharacterRevision > baseCharacterRevision)
                    return false;
            if (!DurableGrantDeliveryPolicy.TryRevalidateReceipts(baseReceipts, ledger,
                    out _)) return false;

            transaction = new DurableGrantRevisionTransaction(authenticatedActor, head,
                baseCharacterRevision, ledger, baseReceipts, reservations);
            failure = DurableGrantRevisionFailure.None;
            return true;
        }

        /// <summary>
        /// Adopts a newer ledger that exactly extends the current one, for a
        /// grant produced while the character is present. The prefix must be
        /// event-for-event identical by full digest: a shorter, replaced or
        /// foreign ledger is refused and the current one is kept.
        /// </summary>
        public bool TryAdvanceLedger(GrantEventLedger next,
            out DurableGrantRevisionFailure failure)
        {
            failure = DurableGrantRevisionFailure.Busy;
            if (!TryEnter()) return false;
            try
            {
                failure = DurableGrantRevisionFailure.InvalidContainer;
                if (next == null) return false;
                GrantEventLedger current;
                CharacterGrantDeliveryReceipts held;
                lock (sync) { current = ledger; held = receipts; }
                failure = DurableGrantRevisionFailure.LedgerNotExtension;
                if (next.CampaignId != current.CampaignId || next.Count < current.Count)
                    return false;
                for (int i = 0; i < current.Count; i++)
                {
                    GrantEventRecord was = current.GetEvent(i);
                    GrantEventRecord now = next.GetEvent(i);
                    if (was == null || now == null || !DurableOperationEncoding.BytesEqual(
                            was.GetEventDigest(), now.GetEventDigest())) return false;
                }
                failure = DurableGrantRevisionFailure.InvalidReceipts;
                if (!DurableGrantDeliveryPolicy.TryRevalidateReceipts(held, next, out _))
                    return false;
                lock (sync) ledger = next;
                failure = DurableGrantRevisionFailure.None;
                return true;
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// The bounded, read-only backlog this character owes right now: the
        /// ledger minus its receipts, in ledger order, bound to the exact head.
        /// It reserves and applies nothing.
        /// </summary>
        public bool TryPlanPending(int maximumPerAttempt, out DurableGrantLoadPlan plan,
            out DurableGrantFailure failure)
            => TryPlanPending(maximumPerAttempt, null, out plan, out failure);

        /// <summary>
        /// As the plain plan, keeping only the events <paramref name="isDue"/>
        /// accepts. An event that is not due stays owed and is counted as pending.
        /// </summary>
        public bool TryPlanPending(int maximumPerAttempt, Func<GrantEventRecord, bool> isDue,
            out DurableGrantLoadPlan plan, out DurableGrantFailure failure)
        {
            GrantEventLedger currentLedger;
            CharacterGrantDeliveryReceipts current;
            lock (sync) { currentLedger = ledger; current = receipts; }
            return DurableGrantLoadPlanner.TryPlan(currentLedger, current, head,
                maximumPerAttempt, isDue, out plan, out failure);
        }

        /// <summary>The seeded operation identity of delivering <paramref name="grant"/> here.</summary>
        public bool TryGetOperationKey(GrantEventRecord grant, out ActorOperationKey key)
            => DurableGrantOperationIdentity.TryDeriveKey(head.CampaignId, actorSteamId,
                grant, out key);

        /// <summary>
        /// Delivers one event through the adapter at the transaction's target
        /// revision. A delivered event is added to this transaction's receipts; an
        /// already-delivered event applies nothing; a refusal changes nothing;
        /// an unresolved outcome keeps the reservation and blocks capture.
        /// Returns false only for invalid inputs, like the adapter.
        /// </summary>
        public bool TryDeliver(GrantEventRecord grant, Func<bool> isCurrent,
            Func<string, int, bool> applyNativeReward,
            out DurableGrantDeliveryOutcome outcome, out DurableGrantFailure failure)
        {
            outcome = DurableGrantDeliveryOutcome.Refused;
            failure = DurableGrantFailure.None;
            // A nested or concurrent attempt is a well-formed refusal made
            // before any callback, as the adapter's own is.
            if (!TryEnter()) return true;
            try
            {
                GrantEventLedger currentLedger;
                CharacterGrantDeliveryReceipts current;
                lock (sync) { currentLedger = ledger; current = receipts; }
                ulong target = TargetCharacterRevision;
                if (!DurableGrantDeliveryAdapter.TryDeliver(grant, currentLedger, current,
                        reservations, actorSteamId, isCurrent, applyNativeReward,
                        () => target, out CharacterGrantDeliveryReceipts next,
                        out outcome, out failure)) return false;
                if (outcome == DurableGrantDeliveryOutcome.Delivered)
                {
                    // The adapter proved the event is the ledger's own; keep
                    // the ledger's record, not the caller's instance.
                    currentLedger.TryFind(grant.OriginCampaignId, grant.EventId,
                        out GrantEventRecord canonical);
                    lock (sync)
                    {
                        receipts = next;
                        delivered.Add(canonical ?? grant);
                    }
                }
                return true;
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// Plans at most <paramref name="maximumPerAttempt"/> pending events and
        /// walks them through the backlog driver in ledger order, with one
        /// reservation set, stopping at the first event that is not delivered.
        /// Present, offline and returning characters differ only in how long the
        /// receipts have been behind the ledger. A nested or concurrent call
        /// returns a stopped, refused outcome before any callback.
        /// </summary>
        public bool TryDeliverBacklog(int maximumPerAttempt, Func<bool> isCurrent,
            Func<string, int, bool> applyNativeReward,
            out DurableGrantBacklogOutcome outcome, out DurableGrantFailure failure)
            => TryDeliverBacklog(maximumPerAttempt, null, isCurrent,
                applyNativeReward == null
                    ? (Func<GrantEventRecord, string, int, bool>)null
                    : (grant, itemId, count) => applyNativeReward(itemId, count),
                out outcome, out failure);

        /// <summary>
        /// The backlog walk for a caller whose world decides when an event can be
        /// delivered and whose native application is bound to the event it
        /// delivers. <paramref name="isDue"/> keeps an event that is not yet
        /// deliverable (for instance, one whose quest has not succeeded in the
        /// loaded save) out of this attempt without skipping or losing it: it
        /// stays owed. <paramref name="applyNativeReward"/> receives the ledger's
        /// own event with its decoded reward. Every other rule is the plain walk's.
        /// </summary>
        public bool TryDeliverBacklog(int maximumPerAttempt, Func<GrantEventRecord, bool> isDue,
            Func<bool> isCurrent, Func<GrantEventRecord, string, int, bool> applyNativeReward,
            out DurableGrantBacklogOutcome outcome, out DurableGrantFailure failure)
        {
            outcome = null;
            GrantEventLedger currentLedger;
            CharacterGrantDeliveryReceipts current;
            lock (sync) { currentLedger = ledger; current = receipts; }
            if (!DurableGrantLoadPlanner.TryPlan(currentLedger, current, head,
                    maximumPerAttempt, isDue, out DurableGrantLoadPlan plan, out failure))
                return false;

            if (!TryEnter())
            {
                outcome = new DurableGrantBacklogOutcome(plan, current, 0, 0, 0, true,
                    DurableGrantDeliveryOutcome.Refused);
                failure = DurableGrantFailure.None;
                return true;
            }
            try
            {
                // The state may have moved between the first read and ownership.
                lock (sync) { currentLedger = ledger; current = receipts; }
                if (!DurableGrantLoadPlanner.TryPlan(currentLedger, current, head,
                        maximumPerAttempt, isDue, out plan, out failure))
                    return false;
                ulong target = TargetCharacterRevision;
                if (!DurableGrantBacklogDelivery.TryDeliverEvents(plan, currentLedger,
                        current, reservations, actorSteamId, isCurrent, applyNativeReward,
                        () => target, out DurableGrantBacklogOutcome result, out failure))
                    return false;

                lock (sync)
                {
                    receipts = result.Receipts;
                    for (int i = 0; i < plan.PlannedCount; i++)
                    {
                        GrantEventRecord grant = plan.GetPlanned(i);
                        if (!current.Contains(grant.OriginCampaignId, grant.EventId) &&
                            result.Receipts.Contains(grant.OriginCampaignId, grant.EventId))
                            delivered.Add(grant);
                    }
                }
                outcome = result;
                return true;
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// Captures the atomic pair of this revision: the profile body read by
        /// <paramref name="captureProfileBody"/> and the receipts committed so
        /// far, at one instant. The transaction is busy for the whole capture and
        /// the call stack's delivery attempt is claimed, so no delivery can
        /// interleave with it and the body is read after every native application
        /// whose receipt it carries. An unresolved delivery does not block it: the
        /// pair is taken without that event's receipt and
        /// <see cref="DurableGrantRevisionSnapshot.UnresolvedDeliveryCount"/> counts
        /// it (never lose an item; accept a possible later duplicate). It refuses
        /// when the fence is lost around the read and when the body is missing.
        /// Nothing is written.
        /// </summary>
        public bool TryCapture(Func<bool> isCurrent, Func<byte[]> captureProfileBody,
            out DurableGrantRevisionSnapshot snapshot,
            out DurableGrantRevisionFailure failure)
        {
            snapshot = null;
            failure = DurableGrantRevisionFailure.InvalidContainer;
            if (isCurrent == null || captureProfileBody == null) return false;
            failure = DurableGrantRevisionFailure.Busy;
            if (!TryEnter()) return false;
            object token = null;
            try
            {
                // Claim the call stack's one delivery attempt for the read: no
                // adapter attempt may start from inside the body callback.
                if (!GrantDeliveryAttemptGuard.TryClaim(out token)) return false;

                failure = DurableGrantRevisionFailure.FenceLost;
                if (!IsCurrent(isCurrent)) return false;

                byte[] body;
                try { body = captureProfileBody(); }
                catch (Exception) { body = null; }
                failure = DurableGrantRevisionFailure.BodyUnavailable;
                if (body == null || body.Length == 0) return false;
                body = (byte[])body.Clone();

                failure = DurableGrantRevisionFailure.FenceLost;
                if (!IsCurrent(isCurrent)) return false;

                GrantEventLedger currentLedger;
                CharacterGrantDeliveryReceipts current;
                GrantEventRecord[] events;
                int unresolved;
                lock (sync)
                {
                    currentLedger = ledger;
                    current = receipts;
                    events = delivered.ToArray();
                    unresolved = reservations.Count;
                }
                var keys = new ActorOperationKey[events.Length];
                failure = DurableGrantRevisionFailure.InvalidContainer;
                for (int i = 0; i < events.Length; i++)
                    if (!DurableGrantOperationIdentity.TryDeriveKey(head.CampaignId,
                            actorSteamId, events[i], out keys[i])) return false;

                snapshot = new DurableGrantRevisionSnapshot(actorSteamId, head,
                    baseRevision, currentLedger, current, body, events, keys,
                    unresolved);
                failure = DurableGrantRevisionFailure.None;
                return true;
            }
            finally
            {
                if (token != null) GrantDeliveryAttemptGuard.Release(token);
                Exit();
            }
        }

        private bool TryEnter()
        {
            lock (sync)
            {
                if (busy) return false;
                busy = true;
                return true;
            }
        }

        private void Exit()
        {
            lock (sync) busy = false;
        }

        private static bool IsCurrent(Func<bool> isCurrent)
        {
            try { return isCurrent(); }
            catch (Exception) { return false; }
        }
    }
}
