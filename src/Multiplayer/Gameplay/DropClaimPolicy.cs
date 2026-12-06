using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    // A claim stays exclusive until canonical removal, an explicit
    // token-matched cancellation before the local grant, or the release of
    // its requester (which can free a drop the requester already collected).
    internal enum DropClaimOutcome
    {
        Invalid,
        Granted,
        DuplicateOfOwnClaim,
        AlreadyClaimed,
        AlreadyRemoved,
        AtCapacity,
        /// <summary>The drop is reserved to its killer (decision 104), and the requester is not that member.</summary>
        ReservedToOther
    }

    internal sealed class DropClaimRecord
    {
        internal ulong Requester;
        internal ulong Attempt;
        internal readonly List<string> Ids = new List<string>();
        internal string ItemId = string.Empty;
        internal int Value;
        // d-wgo7a: the count this grant gives (1..Value). A whole-stack grant has Count == Value.
        internal int Count;
        // Phase A SAVECUT: when the grant was made (the host's clock). A live record is an uncollected grant.
        internal float GrantedAt;
        // Phase A WP-14: the session binding the grant was published in. A decline clears the grant only in this session.
        // Null until the grant is bound, and a null session is never matched, so an unbound grant falls back to its timer.
        internal object Session;
        // The exact session in which the durable winner was offered this open reservation on bind.
        internal object OpenOfferSession;
    }

    /// <summary>
    /// Shared framing and arbitration rules for the host-claim drop pickup.
    /// Senders and receivers use the same bounds so a claim this build can
    /// produce is always a claim the other side can parse, without trusting
    /// the announced id count. The table is pure state: no Unity, no sockets,
    /// and every time-dependent decision takes the caller's current time.
    /// </summary>
    internal static class DropClaimPolicy
    {
        // A drop can carry its own sender's id plus the aliases learned from
        // merged remote creates; four bounds that without letting a malformed
        // request bloat the arbiter's table.
        internal const int MaxIdsPerRequest = 4;

        // d-wgo7b: the claim request tail carries its own version step: the version byte, the item, the value, the
        // position, then the requested count and the claimant's capacity (0 count is the whole stack).
        internal const byte ClaimRequestVersion = 2;

        internal const int ClaimIdMaxLength = 32;

        // The longest drop item id a claim carries. The receiver and the round both refuse a longer one.
        internal const int MaxItemIdLength = 128;

        // Tombstone cache lifetime; unresolved grants do NOT expire.
        internal const float ClaimTtlSeconds = 30f;

        // Retry interval for the same attempt; never a permission to award.
        internal const float PendingClaimTimeoutSeconds = 2f;

        // Tombstones are keyed by id and pruned by age, but a hostile stream
        // of distinct ids must not grow the table without limit.
        internal const int MaxTombstones = 1024;
        internal const int MaxLiveClaims = 256;

        // Canonical numeric owner:serial identity, exactly as the drop map uses.
        internal static bool IsSaneClaimId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > ClaimIdMaxLength) return false;
            int colon = id.IndexOf(':');
            return colon > 0 && colon < id.Length - 1 &&
                ulong.TryParse(id.Substring(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out ulong owner) && owner != 0 &&
                uint.TryParse(id.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out uint serial) && serial != 0 &&
                id == owner.ToString(CultureInfo.InvariantCulture) + ":" + serial.ToString(CultureInfo.InvariantCulture);
        }

        internal static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        // Decision W-D4 (inventory 1 8575 row 2): the host refuses a drop claim whose claimant stands farther
        // from the drop than the combat reach bound. The value equals InteractionAdmissionPolicy.DefaultMaximumRange,
        // and a source-pinned test keeps the two equal. It is uncalibrated.
        internal const float ClaimReachRange = 960f;

        // True only when the claimant's avatar, as the host sees it, is placed, both positions are finite, and the
        // distance in the plane is within the bound, inclusive. An unplaced avatar is out of reach (fail closed).
        // The z axis is ignored, as the combat reach observation ignores it.
        internal static bool IsWithinClaimReach(bool located, float actorX, float actorY, float dropX, float dropY)
        {
            if (!located || !IsFinite(actorX) || !IsFinite(actorY) || !IsFinite(dropX) || !IsFinite(dropY))
                return false;
            double deltaX = (double)actorX - dropX;
            double deltaY = (double)actorY - dropY;
            double range = ClaimReachRange;
            return (deltaX * deltaX) + (deltaY * deltaY) <= range * range;
        }

        // DropCollectorComponent's partial-stack branch mutates inventory
        // directly, bypassing CollectDrop. Only whole-stack claims are wired.
        internal static int WholeStackCollectableCount(int available, int value) =>
            value > 0 && available >= value ? value : 0;

        /// <summary>
        /// d-wgo7c. The native partial branch (DropCollectorComponent.CheckDrop) takes a count strictly between zero and the
        /// drop's value. Only that case is intercepted: a whole stack, an empty pickup and a tech point keep today's path.
        /// </summary>
        internal static class DropPartialIntercept
        {
            internal static bool Applies(int available, int value, bool techPoint) =>
                !techPoint && value > 1 && available > 0 && available < value;
        }

        /// <summary>
        /// d-wgo7a. A claim count is 0 (the whole stack) or an explicit count in 1..value that the claimant can take
        /// (at most its capacity). Anything else is invalid, so a claim above the drop's value or the claimant's room is refused.
        /// </summary>
        internal static bool IsValidClaimCount(int count, int value, int capacity)
        {
            if (count == 0) return value > 0;
            return count > 0 && value > 0 && count <= value && count <= capacity;
        }

        // Absolute-time expiry shared by the arbiter's TTL sweep and the
        // claimant's pending-claim timeout so both compare time the same way.
        internal static bool IsExpired(float now, float registeredAt, float ttlSeconds)
        {
            return now - registeredAt > ttlSeconds;
        }

        // Reads the claim-id block that follows the sequence: an announced
        // count plus that many ids. The count must be in
        // [1, MaxIdsPerRequest], every id must pass the structural bound, and
        // duplicates collapse. A malformed or truncated block is rejected as
        // a whole request instead of applying a partial id set.
        internal static bool TryReadClaimIds(BinaryReader reader, out List<string> ids)
        {
            ids = null;
            if (reader == null)
                return false;

            try
            {
                ushort announced = reader.ReadUInt16();
                if (announced < 1 || announced > MaxIdsPerRequest)
                    return false;

                var read = new List<string>(announced);
                for (int i = 0; i < announced; i++)
                {
                    string id = BoundedBinaryReads.ReadString(reader);
                    if (!IsSaneClaimId(id))
                        return false;
                    if (!read.Contains(id))
                        read.Add(id);
                }

                if (read.Count == 0)
                    return false;

                ids = read;
                return true;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
            catch (ArgumentException)
            {
                // A length prefix BinaryReader itself rejects is malformed.
                return false;
            }
        }
    }

    /// <summary>
    /// What the arbiter's claim book holds for the drop a collect frame names,
    /// as seen from the frame's sender.
    /// </summary>
    internal enum DropCollectClaimState : byte
    {
        /// <summary>No live claim on any of the frame's ids and no removal remembered.</summary>
        Unclaimed = 0,

        /// <summary>The sender holds the live claim: it won the pickup.</summary>
        HeldBySender = 1,

        /// <summary>Another peer holds the live claim: that peer won the pickup.</summary>
        HeldByOther = 2,

        /// <summary>The arbiter already settled this drop; a removal is remembered.</summary>
        AlreadyRemoved = 3
    }

    /// <summary>What a receiver does with one drop-collect frame (combat sub-type 3).</summary>
    internal enum DropCollectVerdict : byte
    {
        /// <summary>
        /// Refused whole: nothing is resolved, removed, tombstoned or granted.
        /// The zero value, so an unset verdict can never read as permission.
        /// </summary>
        Refuse = 0,

        /// <summary>Applied: the arbiter's book gives the sender this drop, or the arbiter itself sent it.</summary>
        Admit = 1,

        /// <summary>
        /// Applied without a claim: a big item is carried overhead by the native
        /// interaction, which never calls CollectDrop and so never asks for a
        /// claim. Nobody else holds one, so nothing is contested.
        /// </summary>
        AdmitCarry = 2,

        /// <summary>
        /// Applied as before, unverified: a member receiver cannot see the
        /// arbiter's book, and the arbiter's own game is checked by the host.
        /// </summary>
        AdmitUnverified = 3,

        /// <summary>
        /// The arbiter already settled this drop. The frame is a repeat; it
        /// changes nothing and is not an offence.
        /// </summary>
        Duplicate = 4
    }

    /// <summary>
    /// Who may remove a ground drop from the world with a collect frame (combat
    /// sub-type 3). The host-arbitrated claim round decides who picks a drop up,
    /// but a collect frame is a separate message, and until now every receiver
    /// removed the named drop for any peer's frame. This is the one rule the
    /// arbiter applies to it: the frame lands only from the peer the claim
    /// round granted the drop to, so the first pickup wins for the frame as it
    /// does for the pickup. A loser's, a forger's and a stale frame change
    /// nothing, and a frame without a canonical drop id names no drop.
    /// </summary>
    internal static class DropCollectAdmission
    {
        internal static DropCollectVerdict Decide(
            bool receiverIsArbiter,
            bool senderIsArbiter,
            bool hasCanonicalNetId,
            DropCollectClaimState claim,
            bool carryClassItem,
            bool reservedToOther = false)
        {
            if (!hasCanonicalNetId)
                return DropCollectVerdict.Refuse;
            // A drop reserved to its killer (decision 104) is refused to anyone else, carry included.
            if (reservedToOther)
                return DropCollectVerdict.Refuse;

            if (!receiverIsArbiter)
                return senderIsArbiter ? DropCollectVerdict.Admit : DropCollectVerdict.AdmitUnverified;

            switch (claim)
            {
                case DropCollectClaimState.HeldBySender:
                    return DropCollectVerdict.Admit;
                case DropCollectClaimState.AlreadyRemoved:
                    return DropCollectVerdict.Duplicate;
                case DropCollectClaimState.Unclaimed:
                    return carryClassItem ? DropCollectVerdict.AdmitCarry : DropCollectVerdict.Refuse;
                default:
                    // Another peer holds the claim, or a state this table does not know.
                    return DropCollectVerdict.Refuse;
            }
        }

        /// <summary>A verdict that lets the frame go on to resolve and remove the drop.</summary>
        internal static bool Applies(DropCollectVerdict verdict) =>
            verdict == DropCollectVerdict.Admit ||
            verdict == DropCollectVerdict.AdmitCarry ||
            verdict == DropCollectVerdict.AdmitUnverified;
    }

    /// <summary>
    /// The arbiter's claim book: live grants, tombstones for canonically
    /// removed ids, and the rules for admitting a new claim. The host owns
    /// one of these; it grants a drop to the first valid request it is asked
    /// about, re-grants idempotently to the same requester, rejects every
    /// other requester while a live claim stands, and forgets on the caller's
    /// schedule. Which request it is asked about first is decided by
    /// <see cref="DropClaimRound"/>, not by arrival.
    /// </summary>
    /// <summary>The reserved drop gate (decision 104): a reserved drop is the reserved member's, and nobody else's.</summary>
    internal static class FloorDropReservedGate
    {
        /// <summary>True when the drop is shared, or the requester is the member it is reserved to.</summary>
        internal static bool MayTake(ulong reservedTo, ulong requester) =>
            reservedTo == 0UL || (requester != 0UL && requester == reservedTo);
    }

    internal sealed class DropClaimTable
    {
        private readonly List<DropClaimRecord> records = new List<DropClaimRecord>();
        private readonly Dictionary<string, float> tombstones =
            new Dictionary<string, float>(StringComparer.Ordinal);

        // Phase D d-save1b2: the drop ids the host's durable receipts hold as collected. Unlike a tombstone these never
        // expire on the claim TTL, so a claim on a collected drop refuses after a host restart too.
        private readonly HashSet<string> durableCollected = new HashSet<string>(StringComparer.Ordinal);

        // Decision 104: a floor drop reserved to its killer. The reservation is not a grant: it writes no record and is
        // never offered at a session bind. It ends when the drop is removed (CancelAndTombstone).
        private readonly Dictionary<string, ulong> reservedDrops = new Dictionary<string, ulong>(StringComparer.Ordinal);

        // d-wgo7a: a partial grant consumed its record without tombstoning its ids. Each id keeps the remaining count, and
        // only a claim naming exactly that remaining count is granted. A whole removal clears the entry.
        private readonly Dictionary<string, int> partialRemaining = new Dictionary<string, int>(StringComparer.Ordinal);

        // A reservation the host made on its own knowledge of a running operation (a trade's overflow drop; a sermon's
        // drops follow the same rule) rather than on a frame the member sent. It lasts until the drop is removed, like
        // the killer's, and also ends when the member it names leaves the session, so the item is never stuck. A floor
        // killer's reservation is not in this set and keeps its own rule.
        private readonly HashSet<string> releasedOnDeparture = new HashSet<string>(StringComparer.Ordinal);

        internal int ReservationCount => reservedDrops.Count;

        internal bool ReserveDrop(string id, ulong member, bool releaseWhenMemberLeaves = false)
        {
            if (!DropClaimPolicy.IsSaneClaimId(id) || member == 0UL) return false;
            if (reservedDrops.TryGetValue(id, out ulong current)) return current == member;
            reservedDrops.Add(id, member);
            if (releaseWhenMemberLeaves) releasedOnDeparture.Add(id);
            return true;
        }

        /// <summary>
        /// The member left the session: the reservations the host made for it with <c>releaseWhenMemberLeaves</c> end, and
        /// those drops are an ordinary pickup for anybody. Nothing else changes: a grant the member already holds keeps its
        /// own rule (decision 100), and a floor killer's reservation is not released here. Returns how many ended.
        /// </summary>
        internal int ReleaseReservationsOfDepartedMember(ulong member)
        {
            if (member == 0UL || releasedOnDeparture.Count == 0) return 0;
            List<string> ended = null;
            foreach (string id in releasedOnDeparture)
            {
                if (reservedDrops.TryGetValue(id, out ulong reservedTo) && reservedTo == member)
                {
                    if (ended == null) ended = new List<string>();
                    ended.Add(id);
                }
            }
            if (ended == null) return 0;
            for (int i = 0; i < ended.Count; i++)
            {
                reservedDrops.Remove(ended[i]);
                releasedOnDeparture.Remove(ended[i]);
            }
            return ended.Count;
        }

        internal bool TryGetReservation(string id, out ulong member) => reservedDrops.TryGetValue(id ?? string.Empty, out member);

        internal int LiveClaimCount => records.Count;
        internal int TombstoneCount => tombstones.Count;

        internal DropClaimOutcome TryBegin(
            ulong requester,
            IList<string> ids,
            string itemId,
            int value,
            float x,
            float y,
            float z,
            float now,
            ulong attempt = 1,
            int count = 0,
            int capacity = int.MaxValue)
        {
            if (requester == 0 || attempt == 0 || string.IsNullOrEmpty(itemId) || itemId.Length > DropClaimPolicy.MaxItemIdLength || value <= 0 ||
                !DropClaimPolicy.IsFinite(x) || !DropClaimPolicy.IsFinite(y) || !DropClaimPolicy.IsFinite(z) ||
                ids == null || ids.Count == 0 || ids.Count > DropClaimPolicy.MaxIdsPerRequest)
            {
                return DropClaimOutcome.Invalid;
            }

            // d-wgo7a: 0 asks for the whole stack. An explicit count is 1..value and at most the claimant's capacity.
            if (!DropClaimPolicy.IsValidClaimCount(count, value, capacity))
                return DropClaimOutcome.Invalid;
            int wanted = count == 0 ? value : count;

            for (int i = 0; i < ids.Count; i++)
            {
                if (!DropClaimPolicy.IsSaneClaimId(ids[i]))
                    return DropClaimOutcome.Invalid;
            }

            for (int i = 0; i < ids.Count; i++)
            {
                if (tombstones.ContainsKey(ids[i]) || durableCollected.Contains(ids[i]))
                    return DropClaimOutcome.AlreadyRemoved;
            }

            for (int i = 0; i < ids.Count; i++)
            {
                if (reservedDrops.TryGetValue(ids[i], out ulong reservedTo) && !FloorDropReservedGate.MayTake(reservedTo, requester))
                    return DropClaimOutcome.ReservedToOther;
            }

            // d-wgo7a: the remainder of a partially granted drop is claimable only at its remaining count.
            for (int i = 0; i < ids.Count; i++)
            {
                if (partialRemaining.TryGetValue(ids[i], out int remaining) && remaining != value)
                    return DropClaimOutcome.Invalid;
            }

            DropClaimRecord match = FindMatch(ids);
            if (match != null)
            {
                if (match.ItemId != itemId || match.Value != value) return DropClaimOutcome.Invalid;
                // A restored reservation has no operation attempt yet. The CombatSync admission path binds it to the
                // winner's fresh request only after checking the exact open durable reservation; until then it is not a
                // duplicate of an arbitrary fresh request.
                return match.Requester == requester && match.Attempt == attempt
                    ? DropClaimOutcome.DuplicateOfOwnClaim
                    : DropClaimOutcome.AlreadyClaimed;
            }
            if (records.Count >= DropClaimPolicy.MaxLiveClaims) return DropClaimOutcome.AtCapacity;

            var record = new DropClaimRecord
            {
                Requester = requester,
                Attempt = attempt,
                ItemId = itemId,
                Value = value,
                Count = wanted,
                GrantedAt = now
            };
            for (int i = 0; i < ids.Count; i++)
            {
                if (!record.Ids.Contains(ids[i]))
                    record.Ids.Add(ids[i]);
            }

            records.Add(record);
            return DropClaimOutcome.Granted;
        }

        /// <summary>
        /// Retires every live claim sharing an id with the canonical removal
        /// and tombstones those ids so no later request can re-grant a drop
        /// that is already gone. The caller's id list may mix ids from both
        /// simulations; all of them are remembered as removed.
        /// </summary>
        internal void CancelAndTombstone(IList<string> ids, float now)
        {
            if (ids == null || ids.Count == 0)
                return;

            for (int i = 0; i < ids.Count; i++)
            {
                reservedDrops.Remove(ids[i]);
                releasedOnDeparture.Remove(ids[i]);
            }

            for (int i = records.Count - 1; i >= 0; i--)
            {
                DropClaimRecord record = records[i];
                for (int idIndex = 0; idIndex < ids.Count; idIndex++)
                {
                    if (record.Ids.Contains(ids[idIndex]))
                    {
                        // Removal through any alias retires every alias of
                        // that record, including ones absent from the notice.
                        for (int alias = 0; alias < record.Ids.Count; alias++)
                        {
                            tombstones[record.Ids[alias]] = now;
                            partialRemaining.Remove(record.Ids[alias]);
                        }
                        records.RemoveAt(i);
                        break;
                    }
                }
            }

            for (int i = 0; i < ids.Count; i++)
            {
                if (DropClaimPolicy.IsSaneClaimId(ids[i]))
                {
                    tombstones[ids[i]] = now;
                    partialRemaining.Remove(ids[i]);
                }
            }

            TrimTombstones();
        }

        // Component disable/enable retains this process-local compatibility
        // boundary with the exact drop lifetime. Durable reconnect/migration
        // reconciliation remains a separate concern.
        internal void Clear()
        {
            records.Clear();
            tombstones.Clear();
            partialRemaining.Clear();
        }

        internal void Sweep(float now)
        {
            // A late removal is not proof the winner failed to receive the
            // item. Only removal or an explicit unawarded cancellation may
            // retire a grant; a clock cannot safely give it to another peer.

            if (tombstones.Count == 0)
                return;

            List<string> stale = null;
            foreach (KeyValuePair<string, float> pair in tombstones)
            {
                if (DropClaimPolicy.IsExpired(
                        now, pair.Value, DropClaimPolicy.ClaimTtlSeconds))
                {
                    if (stale == null)
                        stale = new List<string>();
                    stale.Add(pair.Key);
                }
            }

            if (stale == null)
                return;

            for (int i = 0; i < stale.Count; i++)
                tombstones.Remove(stale[i]);
        }

        private DropClaimRecord FindMatch(IList<string> ids)
        {
            for (int i = 0; i < records.Count; i++)
            {
                DropClaimRecord record = records[i];
                for (int idIndex = 0; idIndex < ids.Count; idIndex++)
                {
                    if (record.Ids.Contains(ids[idIndex]))
                        return record;
                }
            }

            return null;
        }

        internal bool CancelUnawarded(ulong requester, ulong attempt, IList<string> ids)
        {
            if (ids == null) return false;
            DropClaimRecord record = FindMatch(ids);
            return record != null && record.Requester == requester && record.Attempt == attempt && records.Remove(record);
        }

        // A requester that is explicitly released cannot finish any outstanding
        // pickup from that membership. Retire only its live grants; removals
        // already recorded in the tombstone table remain authoritative.
        internal int CancelUnawardedForRequester(ulong requester)
        {
            if (requester == 0UL) return 0;
            int removed = 0;
            for (int i = records.Count - 1; i >= 0; i--)
            {
                if (records[i].Requester != requester) continue;
                records.RemoveAt(i);
                removed++;
            }
            return removed;
        }

        // Owner decision 100: a reservation survives its winner's departure. Only an explicit unawarded release (a decline,
        // a cancel the host records as released) retires a grant, so a departed winner keeps its drop reserved.
        // Read-only: true when the live grant on these ids is this requester's grant of this attempt. A restored
        // reservation (attempt zero) matches the requester alone.
        internal bool IsDeclinableGrant(ulong requester, ulong attempt, IList<string> ids, object session)
        {
            DropClaimRecord record = session == null || ids == null ? null : FindMatch(ids);
            return record != null && record.Requester == requester && record.Attempt == attempt &&
                ReferenceEquals(record.Session, session);
        }

        /// <summary>
        /// Phase D d-drop3 (orchestrator note DO). Retires this requester's live grant on these ids, whatever its attempt.
        /// Used only after the host has written the Released row of an open reservation the requester wins.
        /// </summary>
        internal bool CancelGrantOfRequester(ulong requester, IList<string> ids)
        {
            DropClaimRecord record = ids == null ? null : FindMatch(ids);
            return record != null && record.Requester == requester && records.Remove(record);
        }

        /// <summary>
        /// d-wgo7a. The collect of a partial grant: the grant's record is consumed, its ids are NOT tombstoned, and each id
        /// keeps the remaining count so the remainder is claimable under the same identity. Only the exact requester and
        /// attempt, taking a positive observed count no greater than the grant, consume it. A count that is not partial
        /// (zero, or the whole value) changes nothing;
        /// a whole removal goes through CancelAndTombstone.
        /// </summary>
        internal bool IsPartialGrantOf(ulong requester, ulong attempt, IList<string> ids, int taken)
        {
            if (requester == 0UL || attempt == 0UL || ids == null || taken <= 0) return false;
            DropClaimRecord record = FindMatch(ids);
            return record != null && record.Requester == requester && record.Attempt == attempt &&
                taken <= record.Count && taken < record.Value;
        }

        internal bool ConsumePartialGrant(ulong requester, ulong attempt, IList<string> ids, int taken)
        {
            if (!IsPartialGrantOf(requester, attempt, ids, taken)) return false;
            DropClaimRecord record = FindMatch(ids);
            int remaining = record.Value - taken;
            records.Remove(record);
            for (int i = 0; i < record.Ids.Count; i++)
                partialRemaining[record.Ids[i]] = remaining;
            return true;
        }

        /// <summary>d-wgo7b. The exact partial grant's remainder (its value less the count taken), read only.</summary>
        internal bool TryPartialRemainderOf(ulong requester, ulong attempt, IList<string> ids, int taken, out int remaining)
        {
            remaining = 0;
            if (!IsPartialGrantOf(requester, attempt, ids, taken)) return false;
            remaining = FindMatch(ids).Value - taken;
            return remaining > 0;
        }

        /// <summary>d-wgo7a. The remaining count of a partially granted drop, or 0 when none of its ids is partially granted.</summary>
        internal int PartialRemainingOf(IList<string> ids)
        {
            if (ids == null) return 0;
            for (int i = 0; i < ids.Count; i++)
                if (ids[i] != null && partialRemaining.TryGetValue(ids[i], out int remaining)) return remaining;
            return 0;
        }

        /// <summary>
        /// d-wgo7c. Restores the remaining count of a partially collected drop after a host restart, so a claim on the
        /// remainder is granted only at exactly that count. Refused for a non-positive count or an id with a live record.
        /// </summary>
        internal bool RestorePartialRemaining(IList<string> ids, int remaining)
        {
            if (ids == null || ids.Count == 0 || remaining <= 0) return false;
            for (int i = 0; i < ids.Count; i++)
            {
                if (!DropClaimPolicy.IsSaneClaimId(ids[i]) || FindMatch(new[] { ids[i] }) != null) return false;
            }
            for (int i = 0; i < ids.Count; i++) partialRemaining[ids[i]] = remaining;
            return true;
        }

        internal bool IsGrantOf(ulong requester, ulong attempt, IList<string> ids)
        {
            DropClaimRecord record = ids == null ? null : FindMatch(ids);
            return record != null && record.Requester == requester &&
                (record.Attempt == attempt || record.Attempt == 0UL);
        }

        /// <summary>
        /// Phase D d-drop3. Restores one durable reservation as a live grant to its winner after a host restart. The
        /// attempt is unknown after a restart, so it remains zero until the exact open row authorizes a fresh claim bind.
        /// </summary>
        internal bool RestoreReservation(ulong requester, string dropId, string itemId, int value)
        {
            if (requester == 0UL || !DropClaimPolicy.IsSaneClaimId(dropId) || string.IsNullOrEmpty(itemId) ||
                itemId.Length > DropClaimPolicy.MaxItemIdLength || value <= 0 || FindMatch(new[] { dropId }) != null ||
                records.Count >= DropClaimPolicy.MaxLiveClaims)
                return false;
            var record = new DropClaimRecord { Requester = requester, Attempt = 0UL, ItemId = itemId, Value = value, Count = value };
            record.Ids.Add(dropId);
            records.Add(record);
            return true;
        }

        // Read-only: lets a round tell a standing grant from one that was
        // cancelled unawarded while the round was still being decided.
        internal bool HasLiveClaim(IList<string> ids)
        {
            return ids != null && FindMatch(ids) != null;
        }

        // Read-only: who holds the standing grant on any of these ids. False
        // when no live claim matches; the out values are then zero. A collect
        // frame is judged against this, so only the winner's collect lands.
        /// <summary>d-wgo7b. The granted count of the live record on these ids (a partial grant names less than its value).</summary>
        internal bool TryGetLiveClaimCount(IList<string> ids, out int count)
        {
            count = 0;
            DropClaimRecord record = ids == null ? null : FindMatch(ids);
            if (record == null) return false;
            count = record.Count;
            return true;
        }

        internal bool TryGetLiveClaimRequester(IList<string> ids, out ulong requester)
        {
            return TryGetLiveClaimIdentity(ids, out requester, out _, out _);
        }

        // The collect arbiter also checks that the exact live drop still has
        // the content the winner's claim was granted for.
        internal bool TryGetLiveClaimIdentity(IList<string> ids, out ulong requester,
            out string itemId, out int value)
        {
            requester = 0UL;
            itemId = null;
            value = 0;
            DropClaimRecord record = ids == null ? null : FindMatch(ids);
            if (record == null)
                return false;
            requester = record.Requester;
            itemId = record.ItemId;
            value = record.Value;
            return true;
        }

        // Read-only: true while any of the ids is remembered as removed.
        internal bool HasTombstone(IList<string> ids)
        {
            if (ids == null)
                return false;
            for (int i = 0; i < ids.Count; i++)
            {
                if (ids[i] != null && (tombstones.ContainsKey(ids[i]) || durableCollected.Contains(ids[i])))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Phase D d-save1b2: remembers the ids of a collected drop durably, from a restored receipt or from a collect
        /// the host has just recorded. Every id must be a canonical claim id; otherwise nothing is remembered.
        /// </summary>
        internal bool RememberCollected(IList<string> ids)
        {
            if (ids == null || ids.Count == 0)
                return false;
            for (int i = 0; i < ids.Count; i++)
            {
                if (!DropClaimPolicy.IsSaneClaimId(ids[i]))
                    return false;
            }

            for (int i = 0; i < ids.Count; i++)
                durableCollected.Add(ids[i]);
            return true;
        }

        /// <summary>
        /// Phase A SAVECUT. True while a live grant names this requester and was made within
        /// <paramref name="window"/> seconds. A live record is a grant whose drop has not been collected: the
        /// collect report retires it. The window is a HEURISTIC bound: the wire has no acknowledgement that a grant
        /// was applied, so a grant older than the window that was never collected does not refuse the requester
        /// (residual). A held request is not a grant and never counts here.
        /// </summary>
        internal bool HasUncollectedFreshGrantTo(ulong requester, float now, float window)
        {
            if (requester == 0UL) return false;
            for (int i = 0; i < records.Count; i++)
                if (records[i].Requester == requester && !DropClaimPolicy.IsExpired(now, records[i].GrantedAt, window))
                    return true;
            return false;
        }

        /// <summary>
        /// Phase A WP-14. Binds the session a grant was published in, so a later decline can be matched to it. Only the
        /// record of this requester and attempt is bound; a record already bound keeps its session.
        /// </summary>
        internal void BindGrantSession(ulong requester, ulong attempt, IList<string> ids, object session)
        {
            if (session == null || ids == null) return;
            DropClaimRecord record = FindMatch(ids);
            if (record != null && record.Requester == requester && record.Attempt == attempt && record.Session == null)
                record.Session = session;
        }

        /// <summary>
        /// Rebinds an open durable reservation to the winner's fresh claim attempt after a session bind. The durable row
        /// authorizes this only for the same requester; this changes the in-memory operation identity and count, never the
        /// winner or reserved value. Without this, a bind offer has attempt zero and cannot safely settle a measured partial.
        /// </summary>
        internal bool TryRebindOpenReservation(ulong requester, ulong attempt, IList<string> ids,
            string itemId, int value, int count, int capacity, object session)
        {
            if (requester == 0UL || attempt == 0UL || session == null || ids == null || ids.Count == 0 ||
                string.IsNullOrEmpty(itemId) || value <= 0 || !DropClaimPolicy.IsValidClaimCount(count, value, capacity))
                return false;
            DropClaimRecord record = FindMatch(ids);
            if (record == null || record.Requester != requester || record.ItemId != itemId || record.Value != value)
                return false;
            if (!ReferenceEquals(record.OpenOfferSession, session)) return false;

            int wanted = count == 0 ? value : count;
            if (record.Attempt == attempt) return record.Count == wanted;
            record.Attempt = attempt;
            record.Count = wanted;
            record.Session = null;
            record.OpenOfferSession = null;
            return true;
        }

        internal bool MarkOpenReservationOffered(ulong requester, string dropId, object session)
        {
            if (requester == 0UL || session == null || !DropClaimPolicy.IsSaneClaimId(dropId)) return false;
            DropClaimRecord record = FindMatch(new[] { dropId });
            if (record == null || record.Requester != requester) return false;
            record.OpenOfferSession = session;
            return true;
        }

        /// <summary>
        /// Phase A WP-14. The member's decline of one granted claim: it retires the live grant only when the grant names
        /// this requester and attempt, names one of these ids, and was published in this same session. Anything else is
        /// refused and changes nothing: another requester's, an unknown id, an older attempt, a stale or unbound session,
        /// and a replay (the grant is already gone). The collect report and the timer stay as they were.
        /// </summary>
        internal bool TryDeclineGrant(ulong requester, ulong attempt, IList<string> ids, object session)
        {
            if (requester == 0UL || attempt == 0UL || session == null || ids == null) return false;
            DropClaimRecord record = FindMatch(ids);
            if (record == null || record.Requester != requester || record.Attempt != attempt ||
                !ReferenceEquals(record.Session, session))
                return false;
            return records.Remove(record);
        }

        // Age prune runs inside every cancel; the hard cap is the backstop
        // against a stream of distinct ids, evicting the oldest tombstones.
        private void TrimTombstones()
        {
            while (tombstones.Count > DropClaimPolicy.MaxTombstones)
            {
                string oldestKey = null;
                float oldestValue = float.MaxValue;
                foreach (KeyValuePair<string, float> pair in tombstones)
                {
                    if (pair.Value < oldestValue)
                    {
                        oldestValue = pair.Value;
                        oldestKey = pair.Key;
                    }
                }

                if (oldestKey == null)
                    return;

                tombstones.Remove(oldestKey);
            }
        }
    }

    /// <summary>
    /// Phase D d-drop3. The host's answer to a member's outcome request for one claim, decided from the host's records
    /// only. Unknown is the answer whenever the host cannot judge; the member then keeps its claim pending and never
    /// guesses.
    /// </summary>
    internal enum DropOutcomeAnswer : byte
    {
        Unknown = 0,
        AwardedToYou = 1,
        AwardedToOther = 2,
        NotAwarded = 3,
        CollectedByYou = 4
    }

    /// <summary>The host's durable row for one drop, as the glue reads it: whether the records can be judged, and the row.</summary>
    internal readonly struct DropRowFacts
    {
        public DropRowFacts(bool judged, byte state, ulong winner)
            : this(judged, state, winner, 0UL, 0)
        {
        }

        /// <summary>d-wgo7b: a partial row also names the attempt it was granted in and the count it gave.</summary>
        public DropRowFacts(bool judged, byte state, ulong winner, ulong attempt, int count)
        {
            Judged = judged;
            State = state;
            Winner = winner;
            Attempt = attempt;
            Count = count;
        }

        public bool Judged { get; }
        public byte State { get; }
        public ulong Winner { get; }
        public ulong Attempt { get; }
        public int Count { get; }
    }

    /// <summary>A reservation the host restores after a restart: the drop, its winner, the item and its value.</summary>
    internal readonly struct DropReservationRow
    {
        public DropReservationRow(string dropId, ulong winner, string itemId, int value)
        {
            DropId = dropId;
            Winner = winner;
            ItemId = itemId;
            Value = value;
        }

        public string DropId { get; }
        public ulong Winner { get; }
        public string ItemId { get; }
        public int Value { get; }
    }

    /// <summary>A member's applied award, held in its machine-local store until the host confirms the collect.</summary>
    internal readonly struct MemberAwardReceipt
    {
        public MemberAwardReceipt(string dropId, ulong attempt, string itemId, int value)
        {
            DropId = dropId;
            Attempt = attempt;
            ItemId = itemId;
            Value = value;
        }

        public string DropId { get; }
        public ulong Attempt { get; }
        public string ItemId { get; }
        public int Value { get; }
    }

    /// <summary>The host-side state of a drop's durable row: none, Collected, Reserved or Released (CampaignRecords values).</summary>
    internal static class DropOutcomePolicy
    {
        /// <summary>The frame version of the outcome request and answer (protocol revision 66, its own step).</summary>
        internal const byte WireVersion = 1;
        internal const byte RowNone = 0;
        internal const byte RowCollected = 1;
        internal const byte RowReserved = 2;
        internal const byte RowReleased = 3;
        /// <summary>d-wgo7b: the drop was partly collected; the drop stays and its remainder is claimable.</summary>
        internal const byte RowPartial = 4;
        /// <summary>The member asks every interval for at most the window after its first timed-out request.</summary>
        internal const float QueryIntervalSeconds = 2f;
        internal const float QueryWindowSeconds = 60f;

        /// <summary>
        /// Decides the answer for <paramref name="asker"/>. <paramref name="judged"/> is false when the host cannot read its
        /// records (no bound campaign, or an id that is not canonical), which answers Unknown. A live grant is the host's
        /// standing award and wins over an absent row; a Collected row settles the drop and names its winner.
        /// </summary>
        internal static DropOutcomeAnswer Decide(ulong asker, bool judged, bool liveGrant, ulong liveHolder,
            byte rowState, ulong rowWinner)
        {
            if (asker == 0UL || !judged) return DropOutcomeAnswer.Unknown;
            if (rowState == RowCollected)
                return rowWinner == asker ? DropOutcomeAnswer.CollectedByYou : DropOutcomeAnswer.AwardedToOther;
            if (liveGrant)
                return liveHolder == asker ? DropOutcomeAnswer.AwardedToYou : DropOutcomeAnswer.AwardedToOther;
            if (rowState == RowReserved)
                return rowWinner == asker ? DropOutcomeAnswer.AwardedToYou : DropOutcomeAnswer.AwardedToOther;
            return DropOutcomeAnswer.NotAwarded;
        }

        /// <summary>
        /// True while a member should send its next outcome request: the window opens at the first timed-out request, the
        /// first outcome request follows one interval later, requests follow every interval, and nothing is sent once the
        /// window is spent.
        /// </summary>
        internal static bool ShouldQuery(float now, float windowStartedAt, float lastQueryAt)
        {
            if (windowStartedAt < 0f || now - windowStartedAt >= QueryWindowSeconds) return false;
            // The first request follows one interval after the window opens; the timed-out claim request is not delayed.
            float since = lastQueryAt < 0f ? windowStartedAt : lastQueryAt;
            return now - since >= QueryIntervalSeconds;
        }
    }

    /// <summary>
    /// d-wgo7b. The partial-collect frame (combat sub-type 28) and the rules a receiver applies to it.
    /// </summary>
    internal static class DropPartialCollectPolicy
    {
        /// <summary>The frame version of the partial collect (protocol revision 66, its own step).</summary>
        internal const byte WireVersion = 1;

        /// <summary>
        /// A receiver reduces its replica only when the replica's current count is exactly the remaining count plus the
        /// taken count. A replay, a stale replica or a mismatched value therefore changes nothing, so each machine
        /// reduces once.
        /// </summary>
        internal static bool ReplicaMayReduce(int current, int taken, int remaining)
        {
            if (taken <= 0 || remaining < 0) return false;
            long expected = (long)remaining + taken;
            return current == expected;
        }

        /// <summary>
        /// The answer to an outcome query for a partial row. Only the winner of that exact attempt is awarded its count.
        /// Any other partial row for the drop makes the answer Unknown, because the asker might still be granted the
        /// remainder; the asker then keeps its claim pending and never guesses.
        /// </summary>
        internal static bool TryDecideAward(ulong asker, ulong attempt, DropRowFacts row, out int count)
        {
            count = 0;
            if (asker == 0UL || attempt == 0UL || !row.Judged || row.State != DropOutcomePolicy.RowPartial) return false;
            if (row.Winner != asker || row.Attempt != attempt || row.Count <= 0) return false;
            count = row.Count;
            return true;
        }
    }

    /// <summary>d-wgo7c. Member-side rule for a partial award: it applies only to the count this claim asked for.</summary>
    internal static class DropPartialAwardRule
    {
        /// <summary>
        /// A partial award applies only when the claim asked for a partial count (below the drop's value) and the grant
        /// names exactly that count. A mismatched or whole count is never applied.
        /// </summary>
        internal static bool MayApply(int claimCount, int claimValue, int grantedCount)
        {
            if (claimValue <= 1 || claimCount <= 0 || claimCount >= claimValue) return false;
            return grantedCount == claimCount;
        }
    }

    /// <summary>What a restart does with one drop's partial rows: the drop's value after the rows, and whether a row matched neither value.</summary>
    internal readonly struct DropPartialRestoreStep
    {
        public DropPartialRestoreStep(string dropId, bool restored, bool reduce, int newValue, bool unmatched)
        {
            DropId = dropId;
            Restored = restored;
            Reduce = reduce;
            NewValue = newValue;
            Unmatched = unmatched;
        }

        public string DropId { get; }
        /// <summary>False when the drop was not restored: its rows are pruned.</summary>
        public bool Restored { get; }
        /// <summary>True when the drop's value changes.</summary>
        public bool Reduce { get; }
        /// <summary>The drop's value after its rows (its remainder, when it has a partial row).</summary>
        public int NewValue { get; }
        /// <summary>True when a row matched neither the save's value nor the value after its collect; the drop is left as it is.</summary>
        public bool Unmatched { get; }
    }

    internal static class DropPartialRestorePolicy
    {
        /// <summary>
        /// d-wgo7c (decision 102, note EC fix 2). A restored drop's partial rows apply in attempt order. For each row: when the
        /// drop's value is the row's remainder, the save already reflects the collect and nothing changes; when the value is the
        /// remainder plus the count taken, the save predates the collect and the row applies (the value becomes the remainder);
        /// otherwise the row is left unapplied and reported. A drop that was not restored is pruned.
        /// </summary>
        internal static List<DropPartialRestoreStep> Plan(IList<DropPartialRow> rows, Func<string, int> restoredValue)
        {
            var steps = new List<DropPartialRestoreStep>();
            if (rows == null || restoredValue == null) return steps;
            var ordered = new List<DropPartialRow>(rows);
            ordered.Sort((x, y) => x.Attempt.CompareTo(y.Attempt));
            var order = new List<string>();
            var byDrop = new Dictionary<string, List<DropPartialRow>>(StringComparer.Ordinal);
            for (int i = 0; i < ordered.Count; i++)
            {
                DropPartialRow row = ordered[i];
                if (!byDrop.TryGetValue(row.DropId, out List<DropPartialRow> list))
                {
                    list = new List<DropPartialRow>();
                    byDrop.Add(row.DropId, list);
                    order.Add(row.DropId);
                }
                list.Add(row);
            }
            foreach (string id in order)
            {
                if (!DropClaimPolicy.IsSaneClaimId(id)) continue;
                int restored = restoredValue(id);
                if (restored < 0)
                {
                    steps.Add(new DropPartialRestoreStep(id, false, false, 0, false));
                    continue;
                }
                long value = restored;
                bool unmatched = false;
                foreach (DropPartialRow row in byDrop[id])
                {
                    if (row.Count <= 0 || row.Remaining <= 0) { unmatched = true; continue; }
                    if (value == row.Remaining) continue;
                    if (value == (long)row.Remaining + row.Count) value = row.Remaining;
                    else unmatched = true;
                }
                steps.Add(new DropPartialRestoreStep(id, true, value != restored, (int)value, unmatched));
            }
            return steps;
        }
    }

    /// <summary>
    /// The claims the host received since it last decided, held back so they
    /// can be decided together. Deciding each claim the moment it arrives
    /// makes arrival order the arbiter, and the host's own pickup arrives
    /// with no latency, so the host would win every drop it reached for.
    /// A round instead orders the contenders of one drop by the shared
    /// host-command tie-break, to which a claim message contributes nothing
    /// (the drop's id may still be one a client minted), and only then asks
    /// the claim table in that order. The table still decides
    /// every outcome, so its grants, tombstones and bounds mean exactly what
    /// they meant before. The round is pure state: the caller supplies the
    /// time, the session epoch, a last-moment admission check and the
    /// publication of each outcome.
    /// </summary>
    internal sealed class DropClaimRound
    {
        // A round lives for one host tick. The bound fails closed: a claim
        // that does not fit is refused at once and never displaces another.
        internal const int MaxCandidates = 64;

        // A session has at most four players, so an equal share guarantees
        // that no player's volume can crowd another player out of a round.
        internal const int MaxCandidatesPerRequester = MaxCandidates / 4;

        // A drop is contended until it is collected and then never again, so
        // it has no revision of its own to feed the tie-break.
        internal const ulong ResourceRevision = 1UL;

        // The rank key of a drop is its host-assigned ordinal (decision AX), written big-endian.
        // No client chooses it: the host binds it when it materializes the drop.
        internal const int RankOrdinalBytes = 8;

        private sealed class Candidate
        {
            internal ulong Requester;
            internal ulong Attempt;
            internal readonly List<string> Ids = new List<string>(DropClaimPolicy.MaxIdsPerRequest);
            internal string ItemId;
            internal int Value;
            internal float X;
            internal float Y;
            internal float Z;
            internal ulong DropOrdinal;
            internal int Count;
            internal int Capacity;
            internal object Tag;
            internal int Group;
            internal HostCommandResourceKey Key;
            internal byte[] Rank;
        }

        private readonly List<Candidate> candidates = new List<Candidate>();

        internal int Count => candidates.Count;

        /// <summary>
        /// Queue one structurally valid claim. False means the claim was not
        /// queued (malformed, unranked, or a bound was reached) and the caller
        /// must answer it now. <paramref name="dropOrdinal"/> is the host's
        /// rank ordinal of the drop the claim resolved to (decision AX); it is
        /// the only input of the drop's rank key. A second copy of a queued
        /// (requester, attempt) is reported as queued without adding anything:
        /// one attempt gets one answer per round, because a denial followed by
        /// a grant for the same attempt would leave a grant nobody is waiting for.
        /// </summary>
        internal bool TryAdd(
            ulong requester,
            ulong attempt,
            IList<string> canonicalIds,
            string itemId,
            int value,
            float x,
            float y,
            float z,
            ulong dropOrdinal,
            object tag,
            int count = 0,
            int capacity = int.MaxValue)
        {
            if (requester == 0 || attempt == 0 || dropOrdinal == 0 || string.IsNullOrEmpty(itemId) || itemId.Length > DropClaimPolicy.MaxItemIdLength || value <= 0 ||
                !DropClaimPolicy.IsFinite(x) || !DropClaimPolicy.IsFinite(y) || !DropClaimPolicy.IsFinite(z) ||
                canonicalIds == null || canonicalIds.Count == 0 ||
                canonicalIds.Count > DropClaimPolicy.MaxIdsPerRequest ||
                !DropClaimPolicy.IsValidClaimCount(count, value, capacity))
            {
                return false;
            }

            for (int i = 0; i < canonicalIds.Count; i++)
            {
                if (!DropClaimPolicy.IsSaneClaimId(canonicalIds[i]))
                    return false;
            }

            int held = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].Requester != requester)
                    continue;
                if (candidates[i].Attempt == attempt)
                    return true;
                held++;
            }

            if (candidates.Count >= MaxCandidates || held >= MaxCandidatesPerRequester)
                return false;

            var candidate = new Candidate
            {
                Requester = requester,
                Attempt = attempt,
                ItemId = itemId,
                Value = value,
                X = x,
                Y = y,
                Z = z,
                DropOrdinal = dropOrdinal,
                Count = count,
                Capacity = capacity,
                Tag = tag
            };
            for (int i = 0; i < canonicalIds.Count; i++)
            {
                if (!candidate.Ids.Contains(canonicalIds[i]))
                    candidate.Ids.Add(canonicalIds[i]);
            }

            candidates.Add(candidate);
            return true;
        }

        /// <summary>
        /// Take one requester's own queued attempt back out, for a cancel or
        /// an immediate denial that reaches the host before the round is
        /// decided. Only the exact (requester, attempt) is touched.
        /// </summary>
        internal bool Withdraw(ulong requester, ulong attempt)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].Requester == requester && candidates[i].Attempt == attempt)
                {
                    candidates.RemoveAt(i);
                    return true;
                }
            }

            return false;
        }

        // A peer release withdraws every candidate from that membership. A
        // round already copied into Resolve still carries its captured
        // membership token, so its admission and publication callbacks refuse
        // it after the release as well.
        internal int WithdrawRequester(ulong requester)
        {
            if (requester == 0UL) return 0;
            int removed = 0;
            for (int i = candidates.Count - 1; i >= 0; i--)
            {
                if (candidates[i].Requester != requester) continue;
                candidates.RemoveAt(i);
                removed++;
            }
            return removed;
        }

        // Phase D decision 76: whether any queued claim names one of these ids. The host's own carry asks it.
        internal bool HasCandidateFor(IList<string> ids)
        {
            for (int i = 0; i < candidates.Count; i++)
                for (int j = 0; j < candidates[i].Ids.Count; j++)
                    if (ids.Contains(candidates[i].Ids[j])) return true;
            return false;
        }

        // Forgets every queued claim without answering it. A claimant that
        // gets no answer retries the same attempt.
        internal void Clear()
        {
            candidates.Clear();
        }

        /// <summary>
        /// Decide every queued claim and empty the round. Claims whose id
        /// sets share an id, directly or through another claim, contend for
        /// one drop. Each contender is ranked by the shared tie-break and the
        /// table is asked in rank order, so the result does not depend on
        /// the order in which the claims were queued. <paramref name="admit"/>
        /// runs immediately before a claim reaches the table; a claim it
        /// refuses is dropped without an outcome and reported to <paramref name="reject"/>.
        /// A candidate whose callback throws is isolated the same way: only that
        /// candidate is lost, the others are still decided, and the first failure
        /// is thrown after the round. Without a session epoch no
        /// contender can be ranked, and every claim is refused as invalid.
        /// </summary>
        internal void Resolve(
            DropClaimTable table,
            ulong sessionEpoch,
            float now,
            Func<object, bool> admit,
            Action<object, DropClaimOutcome> publish,
            Action<object, string> reject = null)
        {
            if (candidates.Count == 0)
                return;

            // The callbacks may queue claims for the next round; they must
            // never see or change the round being decided.
            Candidate[] round = candidates.ToArray();
            candidates.Clear();

            for (int i = 0; i < round.Length; i++)
                round[i].Group = i;
            for (int i = 1; i < round.Length; i++)
            {
                for (int j = 0; j < i; j++)
                {
                    if (round[i].Group != round[j].Group && SharesId(round[i], round[j]))
                        Merge(round, round[i].Group, round[j].Group);
                }
            }

            // One key per drop: the smallest host ordinal among its contenders.
            // Contenders of one drop share that ordinal, so every one of them
            // derives the same key whichever alias it names. No id text is
            // hashed, so a client cannot change the key by choosing an id.
            var groupOrdinal = new ulong[round.Length];
            var groupIds = new List<string>[round.Length];
            for (int i = 0; i < round.Length; i++)
            {
                int group = round[i].Group;
                if (groupIds[group] == null)
                    groupIds[group] = new List<string>();
                for (int idIndex = 0; idIndex < round[i].Ids.Count; idIndex++)
                {
                    string id = round[i].Ids[idIndex];
                    if (!groupIds[group].Contains(id))
                        groupIds[group].Add(id);
                }
                if (groupOrdinal[group] == 0UL || round[i].DropOrdinal < groupOrdinal[group])
                    groupOrdinal[group] = round[i].DropOrdinal;
            }

            for (int i = 0; i < round.Length; i++)
            {
                Candidate candidate = round[i];
                HostCommandResourceKey key;
                byte[] rank;
                if (table != null &&
                    HostCommandResourceKey.TryCreate(
                        HostCommandFamily.Pickup,
                        BigEndianBytes(groupOrdinal[candidate.Group]),
                        out key) &&
                    HostCommandTieBreak.TryRank(
                        sessionEpoch,
                        key,
                        ResourceRevision,
                        candidate.Requester,
                        out rank))
                {
                    candidate.Key = key;
                    candidate.Rank = rank;
                }
            }

            Array.Sort(round, CompareCandidates);

            // Each candidate is decided on its own. A callback that throws ends
            // only that candidate: the rest of the round is still decided and
            // answered, and the first failure is thrown once the round is done.
            Exception failure = null;
            for (int i = 0; i < round.Length; i++)
            {
                Candidate candidate = round[i];
                try
                {
                    if (candidate.Rank == null)
                    {
                        if (publish != null)
                            publish(candidate.Tag, DropClaimOutcome.Invalid);
                        continue;
                    }

                    if (admit != null && !admit(candidate.Tag))
                    {
                        Reject(reject, candidate.Tag, "not admitted");
                        continue;
                    }

                    // Two contenders of one drop can name disjoint aliases that
                    // only a third claim links. The table cannot see that link,
                    // so a standing claim or a removal on any id of the group is
                    // looked up before the table is asked, and a grant the table
                    // gives on top of either is taken back.
                    bool groupHeld = table.HasLiveClaim(groupIds[candidate.Group]);
                    bool groupRemoved = table.HasTombstone(groupIds[candidate.Group]);
                    DropClaimOutcome outcome = table.TryBegin(
                        candidate.Requester,
                        candidate.Ids,
                        candidate.ItemId,
                        candidate.Value,
                        candidate.X,
                        candidate.Y,
                        candidate.Z,
                        now,
                        candidate.Attempt,
                        candidate.Count,
                        candidate.Capacity);
                    if (outcome == DropClaimOutcome.Granted && (groupHeld || groupRemoved))
                    {
                        table.CancelUnawarded(candidate.Requester, candidate.Attempt, candidate.Ids);
                        outcome = groupRemoved
                            ? DropClaimOutcome.AlreadyRemoved
                            : DropClaimOutcome.AlreadyClaimed;
                    }

                    if (publish != null)
                        publish(candidate.Tag, outcome);
                }
                catch (Exception ex)
                {
                    if (failure == null) failure = ex;
                    Reject(reject, candidate.Tag, "a callback threw " + ex.GetType().Name);
                }
            }

            if (failure != null)
                throw new InvalidOperationException("A drop claim round callback failed.", failure);
        }

        private static byte[] BigEndianBytes(ulong value)
        {
            var bytes = new byte[RankOrdinalBytes];
            for (int i = RankOrdinalBytes - 1; i >= 0; i--)
            {
                bytes[i] = (byte)(value & 0xFF);
                value >>= 8;
            }
            return bytes;
        }

        private static void Reject(Action<object, string> reject, object tag, string reason)
        {
            if (reject != null)
                reject(tag, reason);
        }

        private static bool SharesId(Candidate left, Candidate right)
        {
            for (int i = 0; i < left.Ids.Count; i++)
            {
                if (right.Ids.Contains(left.Ids[i]))
                    return true;
            }

            return false;
        }

        private static void Merge(Candidate[] round, int from, int to)
        {
            for (int i = 0; i < round.Length; i++)
            {
                if (round[i].Group == from)
                    round[i].Group = to;
            }
        }

        // Drops in key order, contenders of one drop in tie-break order. A
        // claim that could not be ranked sorts first and is refused.
        private static int CompareCandidates(Candidate left, Candidate right)
        {
            if ((left.Rank == null) != (right.Rank == null))
                return left.Rank == null ? -1 : 1;
            int byKey = left.Key.CompareTo(right.Key);
            if (byKey != 0)
                return byKey;
            return HostCommandTieBreak.Compare(
                left.Rank,
                left.Requester,
                left.Attempt,
                right.Rank,
                right.Requester,
                right.Attempt);
        }
    }
}
