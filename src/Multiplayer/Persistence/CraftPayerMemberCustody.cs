using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>What the host does with a member-paid start's custody record (Phase A WP-6 stage 2, sub-slice iii-b).</summary>
    internal enum MemberRecordVerdict : byte
    {
        Created = 1,
        Unbound = 2,
        NoDocuments = 3,
        AmountMismatch = 4,
        RefundOwedAtStation = 5,
        ItemHold = 6,
        AddRefused = 7,
        StationHeld = 8
    }

    /// <summary>
    /// The host's pure decisions for member-payer custody records (WP-6 stage 2, iii-b). Each decision reads the
    /// live set and changes it only in the stated way. Every function is fail-closed: a false or refused answer
    /// leaves the record as it was, and the start, the order or the result is then not applied.
    /// </summary>
    /// <summary>
    /// The host's step for a member's order, decided immediately before any mark (WP-6 break 15). A payer that is away
    /// gets its refusal and its record stays Held: no mark, no order.
    /// </summary>
    internal enum MemberOrderStep : byte
    {
        PayerAway = 1,
        Mark = 2
    }

    internal static class CraftPayerMemberCustody
    {
        /// <summary>
        /// Record creation after an accepted start claim by a member. Refused when the set is not bound, when the item
        /// hold is active, when the station's craft amount is not the claimed amount, or when the station already has a
        /// RefundOwed record. A stale Held record of the station is retired first. Nothing changes on a refusal.
        /// </summary>
        public static MemberRecordVerdict CreateStartRecord(CraftPayerCustodyLiveSet custody, bool itemHoldActive,
            ulong payer, Guid custodyId, long uniqueId, string objectId, string tag, float x, float y, float z,
            string recipe, int craftAmount, int claimedAmount, int durabilityCredit, byte durabilityIndex,
            IList<byte[]> documents, out CraftPayerCustodyRecord record)
        {
            record = null;
            if (custody == null) return MemberRecordVerdict.Unbound;
            if (documents == null || documents.Count == 0) return MemberRecordVerdict.NoDocuments;
            if (itemHoldActive) return MemberRecordVerdict.ItemHold;
            if (craftAmount != claimedAmount) return MemberRecordVerdict.AmountMismatch;
            if (custody.TryGetByStation(uniqueId, out CraftPayerCustodyRecord existing))
            {
                // A station-held record is never retired silently: the caller refunds it first (K-Q4).
                if (existing.IsStationHeld) return MemberRecordVerdict.StationHeld;
                if (existing.State != CraftPayerCustodyState.Held) return MemberRecordVerdict.RefundOwedAtStation;
                // The job that held this station before has ended, so its Held record leaves before this one is kept.
                custody.TryRetire(existing.CustodyId);
            }
            if (!CraftPayerCustodyRecord.TryCreate(custodyId, payer, CraftPayerCustodyState.Held, 0UL, uniqueId,
                    objectId, tag, x, y, z, recipe, claimedAmount, claimedAmount, durabilityCredit, durabilityIndex,
                    documents, out record) || !custody.TryAdd(record))
            {
                record = null;
                return MemberRecordVerdict.AddRefused;
            }
            return MemberRecordVerdict.Created;
        }

        /// <summary>
        /// Record creation after a host-run automatic or worker start that took materials (K-Q4). The record is held for the
        /// station: payer zero, Held, no canceller. Refused when the set is not bound, when the item hold is active, when
        /// the documents are missing, or when the station still holds a record (the caller refunds that one first, so
        /// nothing is retired silently). Nothing changes on a refusal.
        /// </summary>
        public static MemberRecordVerdict CreateStationRecord(CraftPayerCustodyLiveSet custody, bool itemHoldActive,
            long uniqueId, Guid custodyId, string objectId, string tag, float x, float y, float z, string recipe,
            int craftAmount, int durabilityCredit, byte durabilityIndex, IList<byte[]> documents,
            out CraftPayerCustodyRecord record)
        {
            record = null;
            if (custody == null) return MemberRecordVerdict.Unbound;
            if (documents == null || documents.Count == 0) return MemberRecordVerdict.NoDocuments;
            if (itemHoldActive) return MemberRecordVerdict.ItemHold;
            if (custody.TryGetByStation(uniqueId, out CraftPayerCustodyRecord existing)) return MemberRecordVerdict.StationHeld;
            if (!CraftPayerCustodyRecord.TryCreate(custodyId, 0UL, CraftPayerCustodyState.Held, 0UL, uniqueId, objectId, tag,
                    x, y, z, recipe, craftAmount, craftAmount, durabilityCredit, durabilityIndex, documents, out record) ||
                !custody.TryAdd(record))
            {
                record = null;
                return MemberRecordVerdict.AddRefused;
            }
            return MemberRecordVerdict.Created;
        }

        /// <summary>
        /// The custody id an order carries for this station. No record means zero: today's credit, no marker. A Held
        /// record is marked RefundOwed for this canceller. A RefundOwed record is reused only for the same canceller;
        /// any other canceller is refused. A record of another payer is refused.
        /// </summary>
        public static bool MarkForOrder(CraftPayerCustodyLiveSet custody, long uniqueId, ulong payer, ulong requester,
            out Guid custodyId)
        {
            custodyId = Guid.Empty;
            if (custody == null || !custody.TryGetByStation(uniqueId, out CraftPayerCustodyRecord record)) return true;
            if (record.Payer != payer) return false;
            if (record.State == CraftPayerCustodyState.Held)
            {
                if (!custody.TryMarkRefundOwed(record.CustodyId, requester)) return false;
            }
            else if (record.State != CraftPayerCustodyState.RefundOwed || record.Canceller != requester)
                return false;
            custodyId = record.CustodyId;
            return true;
        }

        /// <summary>The gate before the mark: only a payer that is still present may be marked.</summary>
        public static MemberOrderStep OrderStep(bool payerPresent) =>
            payerPresent ? MemberOrderStep.Mark : MemberOrderStep.PayerAway;

        /// <summary>True when the result's order is the one this record was marked for: same payer, station and canceller.</summary>
        public static bool ResultMatches(CraftPayerCustodyLiveSet custody, Guid custodyId, ulong payer, ulong requester,
            long uniqueId)
        {
            if (custody == null || custodyId == Guid.Empty || !custody.TryGet(custodyId, out CraftPayerCustodyRecord record))
                return false;
            return record.State == CraftPayerCustodyState.RefundOwed && record.Payer == payer &&
                record.Canceller == requester && record.StationUniqueId == uniqueId;
        }

        /// <summary>
        /// The host's retire on a payer's result. Only Settled or AlreadySettled retires a matching RefundOwed record. A
        /// timeout, a failure or any other outcome never retires it.
        /// </summary>
        public static bool RetireOnResult(CraftPayerCustodyLiveSet custody, Guid custodyId, ulong payer, ulong requester,
            long uniqueId, byte outcome, byte settledOutcome, byte alreadySettledOutcome)
        {
            if (outcome != settledOutcome && outcome != alreadySettledOutcome) return false;
            if (!ResultMatches(custody, custodyId, payer, requester, uniqueId)) return false;
            return custody.TryRetire(custodyId);
        }

        /// <summary>
        /// Whether the periodic reconcile reverts a RefundOwed record to Held once no settlement is live for it (R8). A host-paid
        /// and a member-paid record revert alike: a lost order or a host restart must not keep the record marked for a canceller
        /// who may never ask again. A repeated order stays idempotent, because the payer's marker holds the custody id.
        /// </summary>
        public static bool RevertsWhenUnordered(CraftPayerCustodyRecord record) =>
            record != null && record.State == CraftPayerCustodyState.RefundOwed;

        /// <summary>
        /// Whether a record was cancelled by another player while its payer was away (note DV). Such a record is owed to the
        /// payer. It is neither reverted by R8 nor retired when its craft ends: only the payer's restore result retires it.
        /// </summary>
        public static bool IsOwedToAway(CraftPayerCustodyRecord record) =>
            record != null && record.State == CraftPayerCustodyState.OwedToAway;

        /// <summary>
        /// The gate before a cancel of a payer's craft is admitted while the payer is away (note DV). Every condition must hold:
        /// the payer is away, the session the request came in is current, the record is Held, names this payer, this station
        /// and this recipe, and the canceller is neither zero nor the payer. Otherwise nothing changes and the cancel is refused.
        /// </summary>
        public static bool AdmitAwayCancel(CraftPayerCustodyRecord record, bool payerAway, bool sessionCurrent, ulong payer,
            ulong requester, long stationUniqueId, string recipeId) =>
            payerAway && sessionCurrent && record != null && record.State == CraftPayerCustodyState.Held &&
            record.Payer == payer && payer != 0UL && requester != 0UL && requester != payer &&
            record.StationUniqueId == stationUniqueId && string.Equals(record.Recipe, recipeId, StringComparison.Ordinal);

        /// <summary>
        /// The owed-to-away records of one payer, for its next bind. Only the named payer's records are returned: another
        /// player's record, including the canceller's, never is.
        /// </summary>
        public static List<CraftPayerCustodyRecord> OwedToAwayFor(CraftPayerCustodyLiveSet custody, ulong payer)
        {
            var owed = new List<CraftPayerCustodyRecord>();
            if (custody == null || payer == 0UL) return owed;
            foreach (CraftPayerCustodyRecord record in custody.Entries())
                if (IsOwedToAway(record) && record.Payer == payer) owed.Add(record);
            return owed;
        }

        /// <summary>
        /// The host's retire on the payer's restore result for an owed-to-away record. Only Settled or AlreadySettled retires it,
        /// and only the record of this payer, this canceller and this station. A second result finds nothing to retire.
        /// </summary>
        public static bool RetireOwedToAwayOnResult(CraftPayerCustodyLiveSet custody, Guid custodyId, ulong payer, ulong canceller,
            long uniqueId, byte outcome, byte settledOutcome, byte alreadySettledOutcome)
        {
            if (custody == null || custodyId == Guid.Empty) return false;
            if (outcome != settledOutcome && outcome != alreadySettledOutcome) return false;
            if (!custody.TryGet(custodyId, out CraftPayerCustodyRecord record)) return false;
            if (!IsOwedToAway(record) || record.Payer != payer || record.Canceller != canceller ||
                record.StationUniqueId != uniqueId) return false;
            return custody.TryRetire(custodyId);
        }

        /// <summary>
        /// A craft that ended while its record is RefundOwed: a member's record is retired without a credit, because the
        /// product was consumed (decision D-b). A host-paid record keeps the existing treatment.
        /// </summary>
        public static bool RetiresWithoutCreditWhenEnded(CraftPayerCustodyRecord record, ulong localSteamId) =>
            record.State == CraftPayerCustodyState.RefundOwed && record.Payer != localSteamId;

        /// <summary>
        /// Restore routing: a Held record of the station names its payer again, for the host's own record and for a
        /// member's record alike. An absent member then gets VerdictPayerAway at the order, as usual.
        /// </summary>
        public static bool RoutesPayerAfterRestart(CraftPayerCustodyRecord record, string recipeId) =>
            record != null && record.State == CraftPayerCustodyState.Held && record.Payer != 0UL && record.Recipe == recipeId;
    }
}
