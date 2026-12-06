using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    public enum GrantDeliveryDisposition
    {
        Deliver,
        AlreadyDelivered,
        AlreadyReserved,
        NotEligible,
        CapacityExceeded,
        InvalidIdentity,
        InvalidContainer
    }

    /// <summary>
    /// Session-scoped in-flight deliveries. A reservation is deliberately not
    /// durable: if a session ends between reserve and commit, the grant becomes
    /// eligible again and a later session retries it. Only a committed receipt is
    /// durable, so exactly-once delivery never depends on a session surviving.
    /// </summary>
    public sealed class GrantReservationSet
    {
        private readonly Dictionary<GrantIdentity, byte> reserved;

        private GrantReservationSet(ulong sessionEpoch)
        {
            SessionEpoch = sessionEpoch;
            reserved = new Dictionary<GrantIdentity, byte>();
        }

        public ulong SessionEpoch { get; }
        public ulong CharacterSteamId { get; private set; }
        public int Count => reserved.Count;

        internal bool TryBindCharacter(ulong steamId)
        {
            if (steamId == 0UL || (CharacterSteamId != 0UL && CharacterSteamId != steamId))
                return false;
            CharacterSteamId = steamId;
            return true;
        }

        /// <summary>Binds reservations to one authenticated session epoch.</summary>
        public static bool TryCreate(
            ulong sessionEpoch,
            out GrantReservationSet reservations)
        {
            reservations = null;
            if (sessionEpoch == 0UL)
                return false;
            reservations = new GrantReservationSet(sessionEpoch);
            return true;
        }

        public bool Contains(GrantIdentity identity)
        {
            return identity.IsValid && reserved.ContainsKey(identity);
        }

        public bool TryAdd(GrantIdentity identity)
        {
            if (!identity.IsValid || reserved.ContainsKey(identity) ||
                reserved.Count >= GrantRecordLimits.MaxEntries)
            {
                return false;
            }
            reserved.Add(identity, 0);
            return true;
        }

        public bool Remove(GrantIdentity identity)
        {
            return identity.IsValid && reserved.Remove(identity);
        }

        public void Clear()
        {
            reserved.Clear();
        }
    }

    /// <summary>
    /// Exactly-once delivery of campaign grants to one character. Eligibility and
    /// delivery are separate facts: the campaign ledger says what the campaign
    /// owes, the character's receipts say what it already received, and the
    /// pending set is their difference. A first join into a progressed campaign
    /// therefore owes every unreceipted grant, while a reconnect owes none.
    /// </summary>
    public static class GrantDeliveryPolicy
    {
        /// <summary>
        /// Grants the campaign owes this character that it has not received, in
        /// canonical order. A missing ledger has no grants; a missing character
        /// record has no receipts, so every eligible grant is pending.
        /// </summary>
        public static List<GrantIdentity> CollectPending(
            CampaignGrantLedger ledger,
            CharacterGrantReceipts receipts)
        {
            var pending = new List<GrantIdentity>();
            CollectPending(ledger, receipts, pending);
            return pending;
        }

        /// <summary>Fills a caller-owned list with the pending grants.</summary>
        public static int CollectPending(
            CampaignGrantLedger ledger,
            CharacterGrantReceipts receipts,
            List<GrantIdentity> destination)
        {
            if (destination == null)
                throw new ArgumentNullException(nameof(destination));
            destination.Clear();
            if (ledger == null)
                return 0;

            for (int i = 0; i < ledger.Count; i++)
            {
                GrantIdentity identity = ledger.GetEntry(i).Identity;
                if (receipts != null && receipts.Contains(identity))
                    continue;
                if (destination.Count >= GrantRecordLimits.MaxEntries)
                    break;
                destination.Add(identity);
            }
            return destination.Count;
        }

        /// <summary>
        /// Decides whether this session may start delivering one grant. A granted
        /// reservation must be committed or aborted; abandoning it leaves the
        /// grant pending for a later session.
        /// </summary>
        public static GrantDeliveryDisposition TryBeginDelivery(
            CampaignGrantLedger ledger,
            CharacterGrantReceipts receipts,
            GrantReservationSet reservations,
            GrantIdentity identity)
        {
            if (reservations == null || receipts == null)
                return GrantDeliveryDisposition.InvalidContainer;
            if (!identity.IsValid)
                return GrantDeliveryDisposition.InvalidIdentity;
            if (ledger == null || !ledger.Contains(identity))
                return GrantDeliveryDisposition.NotEligible;
            if (!reservations.TryBindCharacter(receipts.SteamId))
                return GrantDeliveryDisposition.InvalidContainer;
            if (receipts.Contains(identity))
                return GrantDeliveryDisposition.AlreadyDelivered;
            if (reservations.Contains(identity))
                return GrantDeliveryDisposition.AlreadyReserved;
            // Do not authorize native application unless its receipt can fit.
            // Include all outstanding reservations, which may commit first.
            if (receipts.Count + reservations.Count >= GrantRecordLimits.MaxEntries ||
                (ulong)receipts.LastOrdinal + (ulong)reservations.Count >= uint.MaxValue ||
                !reservations.TryAdd(identity))
            {
                return GrantDeliveryDisposition.CapacityExceeded;
            }
            return GrantDeliveryDisposition.Deliver;
        }

        /// <summary>
        /// Adds a receipt to the in-memory record, then releases the reservation.
        /// The caller must persist it atomically with the native reward mutation.
        /// Committing an already-received grant is an idempotent success. A failed
        /// commit keeps the reservation so the caller can retry or abort, and no
        /// receipt is fabricated.
        /// </summary>
        public static bool TryCommitDelivery(
            CharacterGrantReceipts receipts,
            GrantReservationSet reservations,
            GrantIdentity identity,
            out GrantRecordFailure failure)
        {
            failure = GrantRecordFailure.InvalidContainer;
            if (receipts == null)
                return false;
            failure = GrantRecordFailure.InvalidIdentity;
            if (!identity.IsValid)
                return false;
            if (receipts.Contains(identity))
            {
                if (reservations != null && reservations.CharacterSteamId == receipts.SteamId)
                    reservations.Remove(identity);
                failure = GrantRecordFailure.None;
                return true;
            }
            if (reservations == null || reservations.CharacterSteamId != receipts.SteamId)
            {
                failure = GrantRecordFailure.InvalidContainer;
                return false;
            }
            if (!reservations.Contains(identity))
            {
                failure = GrantRecordFailure.NotReserved;
                return false;
            }
            if (!receipts.TryAddNext(identity, out _, out failure))
                return false;
            reservations?.Remove(identity);
            failure = GrantRecordFailure.None;
            return true;
        }

        /// <summary>
        /// Releases a reservation without a receipt, for example after a rejected
        /// native application. The grant stays pending and can be retried.
        /// </summary>
        public static bool TryAbortDelivery(
            GrantReservationSet reservations,
            GrantIdentity identity)
        {
            return reservations != null && reservations.Remove(identity);
        }
    }
}
