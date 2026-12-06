using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Session-scoped in-flight deliveries for the immutable event model. A
    /// reservation is deliberately not durable: if the session ends between
    /// reserve and commit, the grant becomes eligible again and a later session
    /// retries it. Only a persisted receipt suppresses a later delivery.
    ///
    /// A set serves one session epoch and, after the first admission, one exact
    /// character. The event identity is the origin campaign plus the event id, so
    /// a receipt inherited from a fork source is never confused with a new event
    /// that happens to share a producer string.
    /// </summary>
    public sealed class DurableGrantReservationSet
    {
        private readonly HashSet<string> reserved;
        private readonly object deliveryAttemptGate = new object();
        private object activeDeliveryAttempt;

        private DurableGrantReservationSet(ulong sessionEpoch)
        {
            SessionEpoch = sessionEpoch;
            reserved = new HashSet<string>(StringComparer.Ordinal);
        }

        public ulong SessionEpoch { get; }
        public ulong CharacterSteamId { get; private set; }
        public int Count => reserved.Count;

        /// <summary>
        /// Creates a reservation set for a nonzero caller-supplied session epoch.
        /// The value is only a label; the runtime caller must independently prove
        /// the authenticated actor and current session, then validate the exact
        /// campaign head, character head, target and ownership before mutation.
        /// </summary>
        public static bool TryCreate(ulong sessionEpoch,
            out DurableGrantReservationSet reservations)
        {
            reservations = null;
            if (sessionEpoch == 0UL) return false;
            reservations = new DurableGrantReservationSet(sessionEpoch);
            return true;
        }

        internal bool TryBindCharacter(ulong steamId)
        {
            if (steamId == 0UL || (CharacterSteamId != 0UL && CharacterSteamId != steamId))
                return false;
            CharacterSteamId = steamId;
            return true;
        }

        public bool Contains(Guid originCampaignId, Guid eventId)
            => IsValid(originCampaignId, eventId) &&
                reserved.Contains(Key(originCampaignId, eventId));

        public bool TryAdd(Guid originCampaignId, Guid eventId)
        {
            if (!IsValid(originCampaignId, eventId) ||
                reserved.Count >= CharacterGrantDeliveryReceipts.MaximumReceipts)
                return false;
            return reserved.Add(Key(originCampaignId, eventId));
        }

        public bool Remove(Guid originCampaignId, Guid eventId)
            => IsValid(originCampaignId, eventId) &&
                reserved.Remove(Key(originCampaignId, eventId));

        public void Clear() => reserved.Clear();

        /// <summary>
        /// Claims the set for one adapter or backlog operation before that
        /// operation invokes caller callbacks. Nested public delivery attempts
        /// against this session are refused, including attempts for a different
        /// event. The owner token lets the backlog invoke its own adapter steps
        /// without reopening the public entry point.
        /// </summary>
        internal bool TryEnterDeliveryAttempt(out object owner)
        {
            owner = null;
            lock (deliveryAttemptGate)
            {
                if (activeDeliveryAttempt != null) return false;
                owner = new object();
                activeDeliveryAttempt = owner;
                return true;
            }
        }

        internal bool IsDeliveryAttemptOwner(object owner)
        {
            lock (deliveryAttemptGate)
                return owner != null && ReferenceEquals(activeDeliveryAttempt, owner);
        }

        internal void ExitDeliveryAttempt(object owner)
        {
            lock (deliveryAttemptGate)
            {
                if (owner != null && ReferenceEquals(activeDeliveryAttempt, owner))
                    activeDeliveryAttempt = null;
            }
        }

        private static bool IsValid(Guid originCampaignId, Guid eventId)
            => originCampaignId != Guid.Empty && eventId != Guid.Empty;

        private static string Key(Guid originCampaignId, Guid eventId)
            => originCampaignId.ToString("N") + ":" + eventId.ToString("N");
    }

    /// <summary>
    /// Exactly-once delivery of immutable personal grant events to one character.
    /// The campaign ledger says which obligations exist; the character's receipts
    /// say which it already received; the pending set is their difference. A
    /// first-time entrant seeds receipts for every event that already exists and
    /// therefore owes only future grants, while an already-enrolled absent
    /// character keeps its old receipts and accrues every event produced while it
    /// was away.
    ///
    /// These are decisions over immutable values, not persistence or native
    /// application. The caller must resolve the exact campaign and character
    /// heads, apply the native reward and publish the returned receipts in the
    /// same character revision. Reserving alone never guarantees a delivery.
    /// </summary>
    public static class DurableGrantDeliveryPolicy
    {
        /// <summary>
        /// Events the campaign owes this character that it has not received, in
        /// ledger order. A missing ledger owes nothing; a null receipt set means
        /// no deliveries yet, so every event is pending.
        /// </summary>
        public static List<GrantEventRecord> CollectPending(GrantEventLedger ledger,
            CharacterGrantDeliveryReceipts receipts)
        {
            var pending = new List<GrantEventRecord>();
            CollectPending(ledger, receipts, pending);
            return pending;
        }

        /// <summary>Fills a caller-owned list with the pending events.</summary>
        public static int CollectPending(GrantEventLedger ledger,
            CharacterGrantDeliveryReceipts receipts, List<GrantEventRecord> destination)
        {
            if (destination == null)
                throw new ArgumentNullException(nameof(destination));
            destination.Clear();
            if (ledger == null) return 0;

            for (int i = 0; i < ledger.Count; i++)
            {
                GrantEventRecord grant = ledger.GetEvent(i);
                if (grant == null) continue;
                if (receipts != null &&
                    receipts.Contains(grant.OriginCampaignId, grant.EventId)) continue;
                if (destination.Count >= CharacterGrantDeliveryReceipts.MaximumReceipts) break;
                destination.Add(grant);
            }
            return destination.Count;
        }

        /// <summary>
        /// Seeds a first-time entrant's receipts from the current ledger: every
        /// event that already exists counts as received at the entrant's revision
        /// one. The character then owes only grants produced after enrollment.
        /// This is content only; the caller must bind it to the accepted entry and
        /// publish it inside that character's record.
        /// </summary>
        public static bool TrySeedFromLedger(ulong actorSteamId, GrantEventLedger ledger,
            out CharacterGrantDeliveryReceipts receipts, out DurableGrantFailure failure)
        {
            receipts = null;
            failure = DurableGrantFailure.InvalidActor;
            if (actorSteamId == 0UL) return false;
            failure = DurableGrantFailure.InvalidContainer;
            if (ledger == null ||
                ledger.Count > CharacterGrantDeliveryReceipts.MaximumReceipts) return false;

            var rows = new GrantDeliveryReceipt[ledger.Count];
            for (int i = 0; i < rows.Length; i++)
            {
                GrantEventRecord grant = ledger.GetEvent(i);
                if (grant == null ||
                    !GrantDeliveryReceipt.TryCreate(actorSteamId, grant.OriginCampaignId,
                        grant.EventId, grant.GetEventDigest(), 1UL, out rows[i], out failure))
                    return false;
            }
            Array.Sort(rows, CharacterGrantDeliveryReceipts.CompareReceipt);
            return CharacterGrantDeliveryReceipts.TryCreate(actorSteamId, rows, ledger,
                out receipts, out failure);
        }

        /// <summary>
        /// Decides whether this session may start delivering one event. A granted
        /// reservation must be committed or aborted; abandoning it leaves the grant
        /// pending for a later session. Admission includes existing receipts and
        /// outstanding reservations before any native application.
        /// </summary>
        public static GrantDeliveryDisposition TryBeginDelivery(GrantEventLedger ledger,
            CharacterGrantDeliveryReceipts receipts,
            DurableGrantReservationSet reservations,
            Guid originCampaignId, Guid eventId)
        {
            if (reservations == null || receipts == null)
                return GrantDeliveryDisposition.InvalidContainer;
            if (originCampaignId == Guid.Empty || eventId == Guid.Empty)
                return GrantDeliveryDisposition.InvalidIdentity;
            if (ledger == null || !ledger.TryFind(originCampaignId, eventId, out _))
                return GrantDeliveryDisposition.NotEligible;
            if (!reservations.TryBindCharacter(receipts.ActorSteamId))
                return GrantDeliveryDisposition.InvalidContainer;
            if (receipts.Contains(originCampaignId, eventId))
                return GrantDeliveryDisposition.AlreadyDelivered;
            if (reservations.Contains(originCampaignId, eventId))
                return GrantDeliveryDisposition.AlreadyReserved;
            if (receipts.Count + reservations.Count >=
                    CharacterGrantDeliveryReceipts.MaximumReceipts ||
                !reservations.TryAdd(originCampaignId, eventId))
            {
                return GrantDeliveryDisposition.CapacityExceeded;
            }
            return GrantDeliveryDisposition.Deliver;
        }

        /// <summary>
        /// Rebuilds the receipt container from its rows and the exact ledger, so a
        /// foreign, stale or digest-drifted receipt set is refused before any
        /// caller reserves, plans or applies a delivery.
        /// </summary>
        internal static bool TryRevalidateReceipts(
            CharacterGrantDeliveryReceipts receipts, GrantEventLedger ledger,
            out DurableGrantFailure failure)
        {
            failure = DurableGrantFailure.InvalidContainer;
            if (receipts == null || ledger == null) return false;
            var rows = new GrantDeliveryReceipt[receipts.Count];
            for (int i = 0; i < rows.Length; i++)
                rows[i] = receipts.GetReceipt(i);
            return CharacterGrantDeliveryReceipts.TryCreate(receipts.ActorSteamId,
                    rows, ledger, out CharacterGrantDeliveryReceipts verified,
                    out failure) && verified != null;
        }

        /// <summary>
        /// Adds one receipt for the reserved event at the exact character revision
        /// the native mutation produced, then releases the reservation. Committing
        /// an already-received event is an idempotent success. A failed commit keeps
        /// the reservation for retry and fabricates no receipt; the caller must
        /// publish the returned receipts together with the native mutation.
        /// </summary>
        public static bool TryCommitDelivery(CharacterGrantDeliveryReceipts receipts,
            DurableGrantReservationSet reservations, GrantEventLedger ledger,
            Guid originCampaignId, Guid eventId, ulong resultingCharacterRevision,
            out CharacterGrantDeliveryReceipts next, out DurableGrantFailure failure)
        {
            next = null;
            failure = DurableGrantFailure.InvalidContainer;
            if (receipts == null || ledger == null) return false;
            failure = DurableGrantFailure.InvalidIdentity;
            if (originCampaignId == Guid.Empty || eventId == Guid.Empty) return false;

            if (receipts.Contains(originCampaignId, eventId))
            {
                if (reservations != null &&
                    reservations.CharacterSteamId == receipts.ActorSteamId)
                    reservations.Remove(originCampaignId, eventId);
                next = receipts;
                failure = DurableGrantFailure.None;
                return true;
            }

            failure = DurableGrantFailure.InvalidContainer;
            if (reservations == null ||
                reservations.CharacterSteamId != receipts.ActorSteamId) return false;
            failure = DurableGrantFailure.NotReserved;
            if (!reservations.Contains(originCampaignId, eventId)) return false;

            if (!receipts.TryAdd(originCampaignId, eventId, resultingCharacterRevision,
                    ledger, out next, out failure)) return false;
            reservations.Remove(originCampaignId, eventId);
            failure = DurableGrantFailure.None;
            return true;
        }

        /// <summary>
        /// Releases a reservation without a receipt, for example after a rejected
        /// native application. The event stays pending and can be retried.
        /// </summary>
        public static bool TryAbortDelivery(DurableGrantReservationSet reservations,
            Guid originCampaignId, Guid eventId)
            => reservations != null && reservations.Remove(originCampaignId, eventId);
    }
}
