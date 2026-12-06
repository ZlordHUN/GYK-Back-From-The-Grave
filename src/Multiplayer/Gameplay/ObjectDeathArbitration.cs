using System;
using System.Collections.Generic;
using System.Text;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The host's answer to one death claim on an ordinary object, as the
    /// decision frame carries it.
    /// </summary>
    internal enum ObjectDeathOutcome : byte
    {
        // Another actor won the object state; the decision names it.
        Lost = 0,
        // The claimant won and runs the zero-health activity once.
        Run = 1,
        // Nothing was decided for this claim; nothing runs.
        Refused = 2,
    }

    /// <summary>
    /// Host-settled deaths of ordinary objects (non-player objects of type
    /// Default, such as trees and stones, whose zero-health activity the game
    /// runs at once). Every claimant's hit, the host's own included, is
    /// deferred into one round on the host's next update; the host ranks every
    /// contender for one object state with the shared tie-break over inputs it
    /// derives itself (the session epoch, the object's resource key and a
    /// revision it owns per object state, and the authenticated actor), so
    /// the host player is an ordinary contender and can lose. The winner's
    /// reservation is in place before any outcome is published. See the
    /// host-settled object deaths design note. These types are pure state:
    /// the caller supplies the time, the session epoch, the authenticated
    /// actors and the checks against the live game.
    /// </summary>
    internal static class ObjectDeathArbitrationPolicy
    {
        // A claimant's own deadline for an answer, shorter than the host's
        // grant, which starts only after the request was sent.
        internal const float ClaimDeadlineSeconds = 8f;
        internal const float GrantSeconds = 10f;
        internal const float SettledSeconds = 10f;

        // A copy that lost waits for the winner's death frame, destroy,
        // replacement or raised health. If none came by the time the winner's
        // grant and its settled state could both have ended, the winner most
        // likely never completed (it left, its answer came too late, or its
        // object was gone), so a later hit may claim the state again. By then
        // the host's grant and settled state for that winner have ended: the
        // host refuses a second run only when it no longer holds the object
        // state (it applied the winner's destroy, or a replacement under
        // another object id).
        internal const float LostRetrySeconds = GrantSeconds + SettledSeconds;

        // A claim on the same ids that reaches the host this soon after an
        // object state ended most likely names the ended state: a request that
        // crossed the winner's death frame, which a replacement keeping both
        // ids cannot be told from. It is refused, not lost, so a late real
        // claim may try again.
        internal const float RecentEndSeconds = 2f;

        internal const int MaxPendingClaims = 64;
        internal const int MaxRetryableStates = DeathClaimPolicy.MaxRecords;
        internal const int MaxRecords = DeathClaimPolicy.MaxRecords;

        // No player wins this many object states inside one grant and settled
        // window, so one modified client cannot fill the host's table and
        // refuse everyone else.
        internal const int MaxLiveRecordsPerActor = 64;

        // The host repeats its first answer to a repeated attempt: the last
        // 64 answers per client, at most 16 clients.
        internal const int MaxAnswersPerActor = 64;
        internal const int MaxAnsweredActors = 16;

        private static readonly byte[] ResourceDomain =
            Encoding.ASCII.GetBytes("gkcoop.object-death.v1\0");

        internal static bool IsDefinedOutcome(byte value) =>
            value <= (byte)ObjectDeathOutcome.Refused;

        // A decision names a winner exactly when the claim lost.
        internal static bool IsConsistentDecision(ObjectDeathOutcome outcome, ulong winner) =>
            outcome == ObjectDeathOutcome.Lost ? winner != 0UL : winner == 0UL;

        // A run carries the host revision of its grant; no other outcome does.
        internal static bool IsConsistentRevision(ObjectDeathOutcome outcome, ulong revision) =>
            outcome == ObjectDeathOutcome.Run ? revision != 0UL : revision == 0UL;

        // A time that cannot be compared starts and settles nothing and ends
        // nothing early.
        internal static bool IsUsableTime(float now) =>
            !float.IsNaN(now) && !float.IsInfinity(now);

        internal static bool IsExpired(float now, float deadline) => !(now < deadline);

        /// <summary>
        /// The one resource of an object state: its unique id and object id
        /// under a domain of their own, in the zero-health terminal's family.
        /// The object id is written as its UTF-16 code units, so two different
        /// ids never share a key. False for an invalid object state.
        /// </summary>
        internal static bool TryCreateResourceKey(
            long uniqueId,
            string objId,
            out HostCommandResourceKey key)
        {
            key = default(HostCommandResourceKey);
            if (!DeathClaimPolicy.IsValidObjectState(uniqueId, objId))
                return false;
            var tuple = new byte[ResourceDomain.Length + 8 + 2 * objId.Length];
            Buffer.BlockCopy(ResourceDomain, 0, tuple, 0, ResourceDomain.Length);
            int offset = ResourceDomain.Length;
            HostCommandResources.WriteUInt64(tuple, offset, unchecked((ulong)uniqueId));
            offset += 8;
            for (int i = 0; i < objId.Length; i++)
            {
                tuple[offset++] = (byte)objId[i];
                tuple[offset++] = (byte)(objId[i] >> 8);
            }
            return HostCommandResourceKey.TryCreate(
                HostCommandFamily.Interaction, tuple, out key);
        }

        internal static ulong NextRevision(ulong revision) =>
            revision == ulong.MaxValue ? 1UL : revision + 1UL;
    }

    /// <summary>
    /// The host's reservation of one object state for the winner of its
    /// round. A grant lasts until the winner's completion settles it, the
    /// winner leaves, or its deadline passes; a settled state still refuses
    /// every later claim until the object is destroyed or replaced, the
    /// winner raises it above zero, or the settled deadline passes. The
    /// instance is the receipt a local host completion settles.
    /// </summary>
    internal sealed class ObjectDeathGrant
    {
        internal ObjectDeathGrant(
            long uniqueId,
            string objId,
            ulong revision,
            ulong winner,
            ulong attempt,
            float deadline)
        {
            UniqueId = uniqueId;
            ObjId = objId ?? string.Empty;
            Revision = revision;
            Winner = winner;
            Attempt = attempt;
            Deadline = deadline;
        }

        internal long UniqueId { get; }
        internal string ObjId { get; }
        internal ulong Revision { get; }
        internal ulong Winner { get; }
        internal ulong Attempt { get; }
        internal bool Settled { get; private set; }
        internal float Deadline { get; private set; }

        internal void Settle(float deadline)
        {
            Settled = true;
            Deadline = deadline;
        }
    }

    /// <summary>
    /// What a destroy or replacement hook captures of one object state before
    /// the native call: the reservation and the revision it held then. Only
    /// these are retired afterwards, so a successor's reservation survives.
    /// </summary>
    internal readonly struct ObjectDeathStateCapture
    {
        internal ObjectDeathStateCapture(
            long uniqueId,
            string objId,
            ulong revision,
            ObjectDeathGrant record,
            object lifetime)
        {
            UniqueId = uniqueId;
            ObjId = objId ?? string.Empty;
            Revision = revision;
            Record = record;
            Lifetime = lifetime;
        }

        internal long UniqueId { get; }
        internal string ObjId { get; }
        internal ulong Revision { get; }
        internal ObjectDeathGrant Record { get; }
        internal object Lifetime { get; }

        internal bool IsValid => DeathClaimPolicy.IsValidObjectState(UniqueId, ObjId);
    }

    /// <summary>
    /// The host's grants and settled states, one per unique id, and the
    /// revision it owns for each object state. A revision is stable for one
    /// object state across refusals, timeouts, fresh attempts and later
    /// rounds, so a claimant cannot reroll its rank by trying again; it moves
    /// on only when the state ends (a destroy or replacement of the captured
    /// state, or the winner of a settled state raising it above zero, even
    /// after the settled record itself ran out), so a successor that keeps
    /// both ids ranks afresh. The revision map holds the 4,096 states ranked
    /// most recently, the least recently ranked first out; an evicted state
    /// ranks afresh. A full grant map gives no new grant instead of
    /// displacing a live one (the round, not this table, also refuses a
    /// winner that already holds 64 live records).
    /// </summary>
    internal sealed class ObjectDeathGrantTable
    {
        private readonly struct RevisionEntry
        {
            internal RevisionEntry(string objId, ulong revision, ulong settledWinner, float endedAt)
            {
                ObjId = objId;
                Revision = revision;
                SettledWinner = settledWinner;
                EndedAt = endedAt;
            }

            internal string ObjId { get; }
            internal ulong Revision { get; }

            // The winner whose completion settled this revision; zero when
            // nothing settled it.
            internal ulong SettledWinner { get; }

            // When the previous state of the same ids ended; NaN when none
            // did.
            internal float EndedAt { get; }
        }

        private readonly struct StateLifetimeEntry
        {
            internal StateLifetimeEntry(string objId, object token)
            {
                ObjId = objId;
                Token = token;
            }

            internal string ObjId { get; }
            internal object Token { get; }
        }

        /// <summary>
        /// The winner of a settled grant whose object state was destroyed or replaced by the winner's own native
        /// activity (decision 106, note ET). It keeps the winner for the settle lifetime, so an object event start that
        /// the winner's replacement overtook can still be admitted. Claims never read it.
        /// </summary>
        private struct RetiredWinner
        {
            internal RetiredWinner(long uniqueId, string objId, ulong winner, float expiresAt)
            {
                UniqueId = uniqueId;
                ObjId = objId;
                Winner = winner;
                ExpiresAt = expiresAt;
            }

            internal long UniqueId { get; }
            internal string ObjId { get; }
            internal ulong Winner { get; }
            internal float ExpiresAt { get; }
        }

        /// <summary>The most retired winners held at once; the oldest is evicted first.</summary>
        internal const int MaxRetiredWinners = 64;

        private readonly List<RetiredWinner> retiredWinners = new List<RetiredWinner>();
        private readonly int capacity;
        private readonly DeathRecordMap<ObjectDeathGrant> records;
        private readonly DeathRecordMap<RevisionEntry> revisions;
        private readonly DeathRecordMap<StateLifetimeEntry> lifetimes;

        internal ObjectDeathGrantTable()
            : this(ObjectDeathArbitrationPolicy.MaxRecords)
        {
        }

        internal ObjectDeathGrantTable(int capacity)
        {
            this.capacity = capacity > 0 ? capacity : 1;
            records = new DeathRecordMap<ObjectDeathGrant>(this.capacity);
            revisions = new DeathRecordMap<RevisionEntry>(this.capacity);
            lifetimes = new DeathRecordMap<StateLifetimeEntry>(this.capacity);
        }

        internal int Count => records.Count;
        internal int RevisionCount => revisions.Count;

        /// <summary>
        /// The host-owned revision of one object state, assigned on first
        /// sight: 1, or the next after an earlier state of the same unique id.
        /// Each use makes the state the most recently ranked. Zero for an
        /// invalid object state.
        /// </summary>
        internal ulong RevisionOf(long uniqueId, string objId)
        {
            if (!DeathClaimPolicy.IsValidObjectState(uniqueId, objId))
                return 0UL;
            if (revisions.TryGet(uniqueId, out RevisionEntry entry))
            {
                if (string.Equals(entry.ObjId, objId, StringComparison.Ordinal))
                {
                    revisions.Put(uniqueId, entry);
                    return entry.Revision;
                }
                ulong next = ObjectDeathArbitrationPolicy.NextRevision(entry.Revision);
                revisions.Put(uniqueId, new RevisionEntry(objId, next, 0UL, float.NaN));
                return next;
            }
            revisions.Put(uniqueId, new RevisionEntry(objId, 1UL, 0UL, float.NaN));
            return 1UL;
        }

        internal object CaptureLifetime(long uniqueId, string objId)
        {
            if (!DeathClaimPolicy.IsValidObjectState(uniqueId, objId))
                return null;
            if (lifetimes.TryGet(uniqueId, out StateLifetimeEntry entry) &&
                string.Equals(entry.ObjId, objId, StringComparison.Ordinal))
            {
                lifetimes.Put(uniqueId, entry);
                return entry.Token;
            }
            object token = new object();
            lifetimes.Put(uniqueId, new StateLifetimeEntry(objId, token));
            return token;
        }

        internal bool IsLifetimeCurrent(long uniqueId, string objId, object lifetime) =>
            lifetime != null && lifetimes.TryGet(uniqueId, out StateLifetimeEntry entry) &&
            string.Equals(entry.ObjId, objId, StringComparison.Ordinal) &&
            ReferenceEquals(entry.Token, lifetime);

        /// <summary>
        /// Whether the previous state of these ids ended less than two seconds
        /// ago. A time that cannot be compared counts as recent.
        /// </summary>
        /// <summary>
        /// The winner of the live or settled grant of one object state, or of a settled grant that its winner's own
        /// destroy or replacement retired within the settle lifetime. Object event admission reads this; claims read
        /// only <see cref="TryGetBlockingWinner"/>, so a retired winner never blocks a claim.
        /// </summary>
        internal bool TryGetGrantOrRetiredWinner(long uniqueId, string objId, float now, out ulong winner)
        {
            if (TryGetBlockingWinner(uniqueId, objId, now, out winner))
                return true;
            SweepRetiredWinners(now);
            foreach (RetiredWinner entry in retiredWinners)
            {
                if (entry.UniqueId == uniqueId && string.Equals(entry.ObjId, objId, StringComparison.Ordinal))
                {
                    winner = entry.Winner;
                    return winner != 0UL;
                }
            }

            winner = 0UL;
            return false;
        }

        private void RememberRetiredWinner(long uniqueId, string objId, ulong winner, float now)
        {
            if (winner == 0UL || !ObjectDeathArbitrationPolicy.IsUsableTime(now))
                return;
            retiredWinners.RemoveAll(entry => entry.UniqueId == uniqueId);
            if (retiredWinners.Count >= MaxRetiredWinners)
                retiredWinners.RemoveAt(0);
            retiredWinners.Add(new RetiredWinner(uniqueId, objId, winner,
                now + ObjectDeathArbitrationPolicy.SettledSeconds));
        }

        private void SweepRetiredWinners(float now)
        {
            if (!ObjectDeathArbitrationPolicy.IsUsableTime(now))
                return;
            retiredWinners.RemoveAll(entry => now >= entry.ExpiresAt);
        }

        internal bool IsRecentlyEnded(long uniqueId, string objId, float now)
        {
            if (!revisions.TryGet(uniqueId, out RevisionEntry entry) ||
                !string.Equals(entry.ObjId, objId, StringComparison.Ordinal) ||
                float.IsNaN(entry.EndedAt))
                return false;
            return !ObjectDeathArbitrationPolicy.IsUsableTime(now) ||
                now < entry.EndedAt + ObjectDeathArbitrationPolicy.RecentEndSeconds;
        }

        // The revision without assigning one; zero when none is held.
        internal ulong PeekRevision(long uniqueId, string objId) =>
            revisions.TryGet(uniqueId, out RevisionEntry entry) &&
            string.Equals(entry.ObjId, objId, StringComparison.Ordinal)
                ? entry.Revision
                : 0UL;

        /// <summary>
        /// The live grant or settled state of one object state. An expired
        /// record is removed and reported as absent; with a time that cannot
        /// be compared the record keeps standing.
        /// </summary>
        internal bool TryGetRecord(
            long uniqueId,
            string objId,
            float now,
            out ObjectDeathGrant record)
        {
            record = null;
            if (!records.TryGet(uniqueId, out ObjectDeathGrant stored) ||
                !string.Equals(stored.ObjId, objId, StringComparison.Ordinal))
                return false;
            if (ObjectDeathArbitrationPolicy.IsUsableTime(now) &&
                ObjectDeathArbitrationPolicy.IsExpired(now, stored.Deadline))
            {
                records.Remove(uniqueId);
                return false;
            }
            record = stored;
            return true;
        }

        // The actor every later claim on the state loses to, while a grant or
        // a settled state stands.
        internal bool TryGetBlockingWinner(
            long uniqueId,
            string objId,
            float now,
            out ulong winner)
        {
            winner = 0UL;
            if (!TryGetRecord(uniqueId, objId, now, out ObjectDeathGrant record))
                return false;
            winner = record.Winner;
            return true;
        }

        /// <summary>
        /// Reserve an object state for the winner of its round. Null for an
        /// invalid input, and when every slot holds a live record: the round
        /// then refuses the state rather than evict another state's
        /// reservation.
        /// </summary>
        internal ObjectDeathGrant Grant(
            long uniqueId,
            string objId,
            ulong revision,
            ulong winner,
            ulong attempt,
            float now)
        {
            if (!DeathClaimPolicy.IsValidObjectState(uniqueId, objId) ||
                revision == 0UL || winner == 0UL || attempt == 0UL ||
                !ObjectDeathArbitrationPolicy.IsUsableTime(now))
                return null;
            if (records.Count >= capacity && !records.TryGet(uniqueId, out _))
            {
                Sweep(now);
                if (records.Count >= capacity)
                    return null;
            }
            var grant = new ObjectDeathGrant(
                uniqueId, objId, revision, winner, attempt,
                now + ObjectDeathArbitrationPolicy.GrantSeconds);
            records.Put(uniqueId, grant);
            return grant;
        }

        /// <summary>
        /// The winner's own death frame settles its grant: only the granted
        /// actor, naming both ids of the grant and the exact attempt and
        /// host revision the grant holds. A frame with no binding settles
        /// nothing, so an unbound death never settles a grant that exists.
        /// </summary>
        internal bool TrySettleRemote(ulong sender, long uniqueId, string objId, bool bound,
            ulong attempt, ulong revision, float now)
        {
            if (!bound || sender == 0UL || !ObjectDeathArbitrationPolicy.IsUsableTime(now) ||
                !TryGetRecord(uniqueId, objId, now, out ObjectDeathGrant record) ||
                record.Settled || record.Winner != sender ||
                record.Attempt != attempt || record.Revision != revision)
                return false;
            Settle(record, now);
            return true;
        }

        /// <summary>
        /// The host's own completion settles exactly the grant it ran under,
        /// never a later grant of the same ids.
        /// </summary>
        internal bool TrySettleLocal(ObjectDeathGrant grant, float now)
        {
            if (grant == null || grant.Settled ||
                !ObjectDeathArbitrationPolicy.IsUsableTime(now) ||
                !TryGetRecord(grant.UniqueId, grant.ObjId, now, out ObjectDeathGrant record) ||
                !ReferenceEquals(record, grant))
                return false;
            Settle(record, now);
            return true;
        }

        // A run that became stale before its native callback releases only its
        // own unsettled reservation, leaving a later hit able to retry.
        internal bool Cancel(ObjectDeathGrant grant)
        {
            if (grant == null || grant.Settled ||
                !records.TryGet(grant.UniqueId, out ObjectDeathGrant current) ||
                !ReferenceEquals(current, grant))
                return false;
            return records.Remove(grant.UniqueId);
        }

        private void Settle(ObjectDeathGrant record, float now)
        {
            record.Settle(now + ObjectDeathArbitrationPolicy.SettledSeconds);
            if (revisions.TryGet(record.UniqueId, out RevisionEntry entry) &&
                string.Equals(entry.ObjId, record.ObjId, StringComparison.Ordinal) &&
                entry.Revision == record.Revision)
            {
                revisions.Put(record.UniqueId,
                    new RevisionEntry(entry.ObjId, entry.Revision, record.Winner, entry.EndedAt));
            }
        }

        // Before a native destroy or replacement of the object state.
        internal ObjectDeathStateCapture Capture(long uniqueId, string objId)
        {
            ObjectDeathGrant record = null;
            if (records.TryGet(uniqueId, out ObjectDeathGrant stored) &&
                string.Equals(stored.ObjId, objId, StringComparison.Ordinal))
                record = stored;
            ulong revision = PeekRevision(uniqueId, objId);
            object lifetime = CaptureLifetime(uniqueId, objId);
            return new ObjectDeathStateCapture(
                uniqueId, objId, revision, record, lifetime);
        }

        /// <summary>
        /// After the native destroy or replacement of a captured state ran:
        /// its own reservation ends and the state's revision moves on, so a
        /// successor that keeps both ids ranks afresh, and claims on the ids
        /// are refused for two seconds. A reservation or a revision made after
        /// the capture is left alone.
        /// </summary>
        internal bool Retire(ObjectDeathStateCapture capture, float now)
        {
            if (!capture.IsValid || capture.Lifetime == null ||
                !lifetimes.TryGet(capture.UniqueId, out StateLifetimeEntry lifetime) ||
                !string.Equals(lifetime.ObjId, capture.ObjId, StringComparison.Ordinal) ||
                !ReferenceEquals(lifetime.Token, capture.Lifetime))
                return false;
            bool changed = false;
            if (capture.Record != null &&
                records.TryGet(capture.UniqueId, out ObjectDeathGrant record) &&
                ReferenceEquals(record, capture.Record))
            {
                if (record.Settled)
                    RememberRetiredWinner(record.UniqueId, record.ObjId, record.Winner, now);
                records.Remove(capture.UniqueId);
                changed = true;
            }
            if (capture.Revision != 0UL &&
                revisions.TryGet(capture.UniqueId, out RevisionEntry revision) &&
                string.Equals(revision.ObjId, capture.ObjId, StringComparison.Ordinal) &&
                revision.Revision == capture.Revision)
            {
                revisions.Put(capture.UniqueId, new RevisionEntry(
                    capture.ObjId,
                    ObjectDeathArbitrationPolicy.NextRevision(revision.Revision),
                    0UL,
                    now));
            }
            lifetimes.Put(capture.UniqueId, new StateLifetimeEntry(capture.ObjId, new object()));
            changed = true;
            return changed;
        }

        /// <summary>
        /// The health update from the winner of a settled state that raises it
        /// above zero (a replacement that keeps the object id arrives this
        /// way) ends that state: its settled record, if still held, and its
        /// revision, even after the settled record ran out; claims on the ids
        /// are then refused for two seconds.
        /// </summary>
        internal bool EndSettledOnWinnerHealth(ulong sender, long uniqueId, string objId, float now)
        {
            if (sender == 0UL || !DeathClaimPolicy.IsValidObjectState(uniqueId, objId))
                return false;
            bool ended = false;
            if (records.TryGet(uniqueId, out ObjectDeathGrant record) &&
                record.Settled && record.Winner == sender &&
                string.Equals(record.ObjId, objId, StringComparison.Ordinal))
            {
                records.Remove(uniqueId);
                ended = true;
            }
            if (revisions.TryGet(uniqueId, out RevisionEntry entry) &&
                string.Equals(entry.ObjId, objId, StringComparison.Ordinal) &&
                entry.SettledWinner == sender)
            {
                revisions.Put(uniqueId, new RevisionEntry(
                    objId, ObjectDeathArbitrationPolicy.NextRevision(entry.Revision), 0UL, now));
                ended = true;
            }
            if (ended)
            {
                object token = new object();
                lifetimes.Put(uniqueId, new StateLifetimeEntry(objId, token));
            }
            return ended;
        }

        // A departed winner cannot complete its grant. A settled state keeps
        // refusing until it ends on its own.
        internal int ReleaseActor(ulong actor)
        {
            if (actor == 0UL)
                return 0;
            return records.RemoveAll((id, record) => !record.Settled && record.Winner == actor);
        }

        internal int Sweep(float now)
        {
            if (!ObjectDeathArbitrationPolicy.IsUsableTime(now))
                return 0;
            return records.RemoveAll((id, record) =>
                ObjectDeathArbitrationPolicy.IsExpired(now, record.Deadline));
        }

        // Removes the expired records and counts the live ones per winner.
        internal Dictionary<ulong, int> SweepAndCountByWinner(float now)
        {
            var counts = new Dictionary<ulong, int>();
            bool usable = ObjectDeathArbitrationPolicy.IsUsableTime(now);
            records.RemoveAll((id, record) =>
            {
                if (usable && ObjectDeathArbitrationPolicy.IsExpired(now, record.Deadline))
                    return true;
                counts.TryGetValue(record.Winner, out int held);
                counts[record.Winner] = held + 1;
                return false;
            });
            return counts;
        }

        internal void Clear()
        {
            records.Clear();
            revisions.Clear();
            lifetimes.Clear();
            retiredWinners.Clear();
        }
    }

    /// <summary>The decision for one candidate of a round.</summary>
    internal readonly struct ObjectDeathDecision
    {
        internal ObjectDeathDecision(ObjectDeathOutcome outcome, ulong winner, ObjectDeathGrant grant)
        {
            Outcome = outcome;
            Winner = winner;
            Grant = grant;
        }

        internal ObjectDeathOutcome Outcome { get; }

        // The actor the claim lost to; zero unless the claim lost.
        internal ulong Winner { get; }

        // The reservation a winning claim runs under; null otherwise.
        internal ObjectDeathGrant Grant { get; }

        internal static ObjectDeathDecision Refused() =>
            new ObjectDeathDecision(ObjectDeathOutcome.Refused, 0UL, null);

        internal static ObjectDeathDecision LostTo(ulong winner) =>
            new ObjectDeathDecision(ObjectDeathOutcome.Lost, winner, null);

        internal static ObjectDeathDecision Run(ObjectDeathGrant grant) =>
            new ObjectDeathDecision(ObjectDeathOutcome.Run, 0UL, grant);
    }

    /// <summary>
    /// The death claims queued for the host's next update: the clients'
    /// requests and the host's own deferred hits together. A round holds at
    /// most 64 candidates and 16 per actor, the host included; one that does
    /// not fit is refused at once and never displaces another.
    /// </summary>
    internal sealed class ObjectDeathRound
    {
        internal const int MaxCandidates = 64;

        // A session has at most four players, so an equal share guarantees
        // that no player's volume can crowd another player out of a round.
        internal const int MaxCandidatesPerActor = MaxCandidates / 4;

        private sealed class Candidate
        {
            internal ulong Actor;
            internal ulong Attempt;
            internal long UniqueId;
            internal string ObjId;
            internal object Tag;
            internal HostCommandResourceKey Key;
            internal byte[] Rank;
        }

        private readonly struct StateKey : IEquatable<StateKey>
        {
            internal StateKey(long uniqueId, string objId)
            {
                UniqueId = uniqueId;
                ObjId = objId;
            }

            private long UniqueId { get; }
            private string ObjId { get; }

            public bool Equals(StateKey other) =>
                UniqueId == other.UniqueId &&
                string.Equals(ObjId, other.ObjId, StringComparison.Ordinal);

            public override bool Equals(object obj) => obj is StateKey other && Equals(other);

            public override int GetHashCode() =>
                unchecked(UniqueId.GetHashCode() * 397 ^ StringComparer.Ordinal.GetHashCode(ObjId ?? string.Empty));
        }

        private readonly List<Candidate> candidates = new List<Candidate>();

        internal int Count => candidates.Count;

        /// <summary>
        /// Queue one claim. False means the claim was not queued (malformed,
        /// an attempt already queued for another object state, or a bound was
        /// reached) and the caller must answer it now. A second copy of a
        /// queued (actor, attempt) for the same object state is reported as
        /// queued without adding anything: one attempt gets one answer per
        /// round.
        /// </summary>
        internal bool TryAdd(ulong actor, ulong attempt, long uniqueId, string objId, object tag)
        {
            if (actor == 0UL || attempt == 0UL ||
                !DeathClaimPolicy.IsValidObjectState(uniqueId, objId))
                return false;

            int held = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].Actor != actor)
                    continue;
                if (candidates[i].Attempt == attempt)
                {
                    return candidates[i].UniqueId == uniqueId &&
                        string.Equals(candidates[i].ObjId, objId, StringComparison.Ordinal);
                }
                held++;
            }

            if (candidates.Count >= MaxCandidates || held >= MaxCandidatesPerActor)
                return false;

            candidates.Add(new Candidate
            {
                Actor = actor,
                Attempt = attempt,
                UniqueId = uniqueId,
                ObjId = objId,
                Tag = tag,
            });
            return true;
        }

        /// <summary>
        /// Whether the actor's attempt is already queued, and whether for the
        /// same object state. The host asks before anything else, so a copy
        /// of a queued attempt costs no search of the world.
        /// </summary>
        internal bool IsQueued(ulong actor, ulong attempt, long uniqueId, string objId, out bool sameState)
        {
            sameState = false;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].Actor != actor || candidates[i].Attempt != attempt)
                    continue;
                sameState = candidates[i].UniqueId == uniqueId &&
                    string.Equals(candidates[i].ObjId, objId, StringComparison.Ordinal);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Whether the round and the actor's share have room for one more
        /// attempt. The host asks before it resolves a request's target, so a
        /// request beyond the bounds costs no search of the world.
        /// </summary>
        internal bool HasRoomFor(ulong actor)
        {
            if (actor == 0UL || candidates.Count >= MaxCandidates)
                return false;
            int held = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].Actor == actor)
                    held++;
            }
            return held < MaxCandidatesPerActor;
        }

        // Take one actor's own queued attempt back out.
        internal bool Withdraw(ulong actor, ulong attempt)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].Actor == actor && candidates[i].Attempt == attempt)
                {
                    candidates.RemoveAt(i);
                    return true;
                }
            }
            return false;
        }

        // A departed actor's candidates leave the round unanswered.
        internal int WithdrawActor(ulong actor)
        {
            if (actor == 0UL)
                return 0;
            int removed = 0;
            for (int i = candidates.Count - 1; i >= 0; i--)
            {
                if (candidates[i].Actor != actor)
                    continue;
                candidates.RemoveAt(i);
                removed++;
            }
            return removed;
        }

        // Forgets every queued claim without answering it.
        internal void Clear()
        {
            candidates.Clear();
        }

        /// <summary>
        /// Decide every queued claim and empty the round. For each object
        /// state: a standing grant or settled state makes every claim lose to
        /// its winner. Otherwise an older attempt of an actor that has a newer
        /// one queued for the state is refused, each claim left is checked
        /// against the live game by <paramref name="admit"/> (a claim that
        /// fails, or whose check throws, is refused), and the claims left are
        /// ranked by the shared tie-break over the session epoch, the state's
        /// resource key, its host-owned revision and the actor. The first
        /// whose actor holds fewer than 64 live records wins (one that holds
        /// 64 is refused) and every other claim loses to it. A second object
        /// state of a unique id already granted in the round, and a state
        /// whose previous state of the same ids ended less than two seconds
        /// ago, is refused. Every
        /// winner's reservation is installed before the first outcome is
        /// published, and the result does not depend on the order in which
        /// the claims were queued. Without a grant table, a session epoch or a
        /// usable time every claim is refused. <paramref name="admit"/> must
        /// not change state; <paramref name="publish"/> may queue claims for
        /// the next round. A callback that throws does not stop the round:
        /// every claim is still answered, and the first exception is thrown
        /// afterwards.
        /// </summary>
        internal void Resolve(
            ObjectDeathGrantTable grants,
            ulong sessionEpoch,
            float now,
            Func<object, bool> admit,
            Action<object, ObjectDeathDecision> publish)
        {
            if (candidates.Count == 0)
                return;

            // The callbacks may queue claims for the next round; they must
            // never see or change the round being decided.
            Candidate[] round = candidates.ToArray();
            candidates.Clear();

            Exception failure = null;
            var decided = new List<KeyValuePair<Candidate, ObjectDeathDecision>>(round.Length);
            var groups = new Dictionary<StateKey, List<Candidate>>();
            var groupOrder = new List<List<Candidate>>();
            bool usable = grants != null && sessionEpoch != 0UL &&
                ObjectDeathArbitrationPolicy.IsUsableTime(now);
            for (int i = 0; i < round.Length; i++)
            {
                Candidate candidate = round[i];
                if (!usable ||
                    !ObjectDeathArbitrationPolicy.TryCreateResourceKey(
                        candidate.UniqueId, candidate.ObjId, out HostCommandResourceKey key))
                {
                    decided.Add(Decide(candidate, ObjectDeathDecision.Refused()));
                    continue;
                }
                candidate.Key = key;
                var state = new StateKey(candidate.UniqueId, candidate.ObjId);
                if (!groups.TryGetValue(state, out List<Candidate> group))
                {
                    group = new List<Candidate>();
                    groups.Add(state, group);
                    groupOrder.Add(group);
                }
                group.Add(candidate);
            }
            groupOrder.Sort((left, right) => left[0].Key.CompareTo(right[0].Key));

            Dictionary<ulong, int> liveRecords = null;
            var grantedIds = new HashSet<long>();
            for (int g = 0; g < groupOrder.Count; g++)
            {
                List<Candidate> group = groupOrder[g];
                group.Sort(CompareByActorThenAttempt);
                Candidate first = group[0];

                if (grants.TryGetBlockingWinner(first.UniqueId, first.ObjId, now, out ulong blocker))
                {
                    for (int i = 0; i < group.Count; i++)
                        decided.Add(Decide(group[i], ObjectDeathDecision.LostTo(blocker)));
                    continue;
                }

                if (grantedIds.Contains(first.UniqueId) ||
                    grants.IsRecentlyEnded(first.UniqueId, first.ObjId, now))
                {
                    for (int i = 0; i < group.Count; i++)
                        decided.Add(Decide(group[i], ObjectDeathDecision.Refused()));
                    continue;
                }

                // Only an actor's newest attempt for the state contends.
                var contenders = new List<Candidate>(group.Count);
                for (int i = 0; i < group.Count; i++)
                {
                    if (HasNewerAttempt(group, group[i]))
                    {
                        decided.Add(Decide(group[i], ObjectDeathDecision.Refused()));
                        continue;
                    }
                    bool admitted;
                    try
                    {
                        admitted = admit == null || admit(group[i].Tag);
                    }
                    catch (Exception ex)
                    {
                        admitted = false;
                        if (failure == null) failure = ex;
                    }
                    if (admitted)
                        contenders.Add(group[i]);
                    else
                        decided.Add(Decide(group[i], ObjectDeathDecision.Refused()));
                }
                if (contenders.Count == 0)
                    continue;

                ulong revision = grants.RevisionOf(first.UniqueId, first.ObjId);
                for (int i = contenders.Count - 1; i >= 0; i--)
                {
                    Candidate candidate = contenders[i];
                    if (revision == 0UL ||
                        !HostCommandTieBreak.TryRank(
                            sessionEpoch, candidate.Key, revision, candidate.Actor,
                            out byte[] rank))
                    {
                        decided.Add(Decide(candidate, ObjectDeathDecision.Refused()));
                        contenders.RemoveAt(i);
                        continue;
                    }
                    candidate.Rank = rank;
                }
                if (contenders.Count == 0)
                    continue;

                contenders.Sort(CompareByTieBreak);
                if (liveRecords == null)
                    liveRecords = grants.SweepAndCountByWinner(now);
                int winnerIndex = -1;
                for (int i = 0; i < contenders.Count; i++)
                {
                    liveRecords.TryGetValue(contenders[i].Actor, out int held);
                    if (held < ObjectDeathArbitrationPolicy.MaxLiveRecordsPerActor)
                    {
                        winnerIndex = i;
                        break;
                    }
                    decided.Add(Decide(contenders[i], ObjectDeathDecision.Refused()));
                }
                if (winnerIndex < 0)
                    continue;

                Candidate winner = contenders[winnerIndex];
                ObjectDeathGrant grant = grants.Grant(
                    winner.UniqueId, winner.ObjId, revision, winner.Actor, winner.Attempt, now);
                if (grant == null)
                {
                    for (int i = winnerIndex; i < contenders.Count; i++)
                        decided.Add(Decide(contenders[i], ObjectDeathDecision.Refused()));
                    continue;
                }
                grantedIds.Add(winner.UniqueId);
                liveRecords.TryGetValue(winner.Actor, out int before);
                liveRecords[winner.Actor] = before + 1;
                decided.Add(Decide(winner, ObjectDeathDecision.Run(grant)));
                for (int i = winnerIndex + 1; i < contenders.Count; i++)
                    decided.Add(Decide(contenders[i], ObjectDeathDecision.LostTo(winner.Actor)));
            }

            if (publish != null)
            {
                for (int i = 0; i < decided.Count; i++)
                {
                    try
                    {
                        publish(decided[i].Key.Tag, decided[i].Value);
                    }
                    catch (Exception ex)
                    {
                        if (failure == null) failure = ex;
                    }
                }
            }
            if (failure != null)
                throw new InvalidOperationException("An object death round callback failed.", failure);
        }

        private static KeyValuePair<Candidate, ObjectDeathDecision> Decide(
            Candidate candidate,
            ObjectDeathDecision decision) =>
            new KeyValuePair<Candidate, ObjectDeathDecision>(candidate, decision);

        private static bool HasNewerAttempt(List<Candidate> group, Candidate candidate)
        {
            for (int i = 0; i < group.Count; i++)
            {
                if (group[i].Actor == candidate.Actor &&
                    group[i].Attempt > candidate.Attempt)
                    return true;
            }
            return false;
        }

        private static int CompareByActorThenAttempt(Candidate left, Candidate right)
        {
            if (left.Actor != right.Actor)
                return left.Actor < right.Actor ? -1 : 1;
            if (left.Attempt != right.Attempt)
                return left.Attempt < right.Attempt ? -1 : 1;
            return 0;
        }

        private static int CompareByTieBreak(Candidate left, Candidate right) =>
            HostCommandTieBreak.Compare(
                left.Rank, left.Actor, left.Attempt,
                right.Rank, right.Actor, right.Attempt);
    }

    /// <summary>One answer the host sent a client.</summary>
    internal readonly struct ObjectDeathAnswer
    {
        internal ObjectDeathAnswer(
            ulong attempt,
            long uniqueId,
            string objId,
            ObjectDeathOutcome outcome,
            ulong winner,
            ulong revision)
        {
            Attempt = attempt;
            UniqueId = uniqueId;
            ObjId = objId ?? string.Empty;
            Outcome = outcome;
            Winner = winner;
            Revision = revision;
        }

        internal ulong Attempt { get; }
        internal long UniqueId { get; }
        internal string ObjId { get; }
        internal ObjectDeathOutcome Outcome { get; }
        internal ulong Winner { get; }
        internal ulong Revision { get; }
    }

    /// <summary>
    /// The answers the host sent each client, the last 64 per client, so a
    /// repeated attempt gets the same answer again. The first answer for an
    /// attempt is the one kept. At most 16 clients are remembered, the oldest
    /// first out; a released client's answers are forgotten.
    /// </summary>
    internal sealed class ObjectDeathAnswerMemory
    {
        private readonly Dictionary<ulong, List<ObjectDeathAnswer>> answers =
            new Dictionary<ulong, List<ObjectDeathAnswer>>();
        private readonly List<ulong> actorOrder = new List<ulong>();

        internal int ActorCount => answers.Count;

        internal int CountFor(ulong actor) =>
            answers.TryGetValue(actor, out List<ObjectDeathAnswer> list) ? list.Count : 0;

        internal bool Remember(ulong actor, ObjectDeathAnswer answer)
        {
            if (actor == 0UL || answer.Attempt == 0UL)
                return false;
            if (!answers.TryGetValue(actor, out List<ObjectDeathAnswer> list))
            {
                if (answers.Count >= ObjectDeathArbitrationPolicy.MaxAnsweredActors)
                {
                    answers.Remove(actorOrder[0]);
                    actorOrder.RemoveAt(0);
                }
                list = new List<ObjectDeathAnswer>();
                answers.Add(actor, list);
                actorOrder.Add(actor);
            }
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Attempt == answer.Attempt)
                    return false;
            }
            list.Add(answer);
            while (list.Count > ObjectDeathArbitrationPolicy.MaxAnswersPerActor)
                list.RemoveAt(0);
            return true;
        }

        internal bool TryGet(ulong actor, ulong attempt, out ObjectDeathAnswer answer)
        {
            answer = default(ObjectDeathAnswer);
            if (!answers.TryGetValue(actor, out List<ObjectDeathAnswer> list))
                return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Attempt == attempt)
                {
                    answer = list[i];
                    return true;
                }
            }
            return false;
        }

        internal bool ForgetActor(ulong actor)
        {
            if (!answers.Remove(actor))
                return false;
            actorOrder.Remove(actor);
            return true;
        }

        internal void Clear()
        {
            answers.Clear();
            actorOrder.Clear();
        }
    }

    /// <summary>What a claimant does with one decision for its claim.</summary>
    internal enum ObjectDeathClaimResult : byte
    {
        // The decision names no pending claim of this game.
        Ignored = 0,
        // Run the activity once from the next update.
        Granted = 1,
        // Another game won: handle the copy as a receiver of its death.
        Lost = 2,
        // Nothing runs; a later hit on the state may claim it again.
        Refused = 3,
    }

    /// <summary>One claim this game is waiting on.</summary>
    internal sealed class ObjectDeathPendingClaim
    {
        internal ObjectDeathPendingClaim(
            ulong attempt,
            long uniqueId,
            string objId,
            object identity,
            float deadline,
            object session,
            ulong actor,
            bool isHost)
        {
            Attempt = attempt;
            UniqueId = uniqueId;
            ObjId = objId ?? string.Empty;
            Identity = identity;
            Deadline = deadline;
            Session = session;
            Actor = actor;
            IsHost = isHost;
        }

        internal ulong Attempt { get; }
        internal long UniqueId { get; }
        internal string ObjId { get; }

        // The caller's capture of the object and world the claim was made in.
        internal object Identity { get; }
        internal float Deadline { get; }
        internal object Session { get; }
        internal ulong Actor { get; }
        internal bool IsHost { get; }
        internal bool Granted { get; private set; }

        // The host revision the run was granted under, from the decision.
        internal ulong Revision { get; private set; }

        // The host's own grant for a claim of its own that won its round,
        // the receipt its completion settles; null for a client's claim.
        internal ObjectDeathGrant Grant { get; private set; }

        internal void MarkGranted(ObjectDeathGrant grant, ulong revision)
        {
            Granted = true;
            Grant = grant;
            Revision = revision;
        }
    }

    /// <summary>
    /// The death claims this game is waiting on, at most one per unique id and
    /// 64 in all, each with an eight-second deadline on this game's clock. A
    /// claim that was refused or went unanswered leaves its object state
    /// retryable: the player's own hits cannot re-arm a spent zero-health
    /// latch, so a later hit on that state may claim it again. A claim that
    /// lost leaves its state waiting for the winner's death frame, destroy,
    /// replacement or raised health; if none of them came after twenty
    /// seconds, the state is retryable too. A copy zeroed by another game's
    /// death frame never is: the state is marked seen dead until its destroy
    /// or replacement.
    /// Retryable, waiting and seen-dead states are bounded, oldest first out.
    /// </summary>
    internal sealed class ObjectDeathPendingClaims
    {
        private readonly struct LostState
        {
            internal LostState(string objId, float retryAt)
            {
                ObjId = objId;
                RetryAt = retryAt;
            }

            internal string ObjId { get; }
            internal float RetryAt { get; }
        }

        private readonly Dictionary<long, ObjectDeathPendingClaim> claims =
            new Dictionary<long, ObjectDeathPendingClaim>();
        private readonly DeathRecordMap<string> retryable;
        private readonly DeathRecordMap<LostState> lost;
        private readonly DeathRecordMap<string> seenDead;

        internal ObjectDeathPendingClaims()
            : this(ObjectDeathArbitrationPolicy.MaxRetryableStates)
        {
        }

        internal ObjectDeathPendingClaims(int retryableCapacity)
        {
            retryable = new DeathRecordMap<string>(retryableCapacity);
            lost = new DeathRecordMap<LostState>(retryableCapacity);
            seenDead = new DeathRecordMap<string>(retryableCapacity);
        }

        internal int Count => claims.Count;
        internal int RetryableCount => retryable.Count;
        internal int LostCount => lost.Count;
        internal int SeenDeadCount => seenDead.Count;

        /// <summary>
        /// Start a claim. False for attempt 0, an attempt already pending, an
        /// invalid object state or time, a unique id with a pending claim, and
        /// beyond 64 pending claims.
        /// </summary>
        internal bool TryBegin(
            ulong attempt,
            long uniqueId,
            string objId,
            object identity,
            float now,
            object session = null,
            ulong actor = 0UL,
            bool isHost = false)
        {
            if (attempt == 0UL ||
                !DeathClaimPolicy.IsValidObjectState(uniqueId, objId) ||
                !ObjectDeathArbitrationPolicy.IsUsableTime(now) ||
                claims.ContainsKey(uniqueId) ||
                claims.Count >= ObjectDeathArbitrationPolicy.MaxPendingClaims)
                return false;
            foreach (ObjectDeathPendingClaim pending in claims.Values)
            {
                if (pending.Attempt == attempt)
                    return false;
            }
            claims.Add(uniqueId, new ObjectDeathPendingClaim(
                attempt, uniqueId, objId, identity,
                now + ObjectDeathArbitrationPolicy.ClaimDeadlineSeconds,
                session, actor, isHost));
            ForgetState(uniqueId, objId);
            return true;
        }

        internal bool IsPending(long uniqueId, string objId) =>
            claims.TryGetValue(uniqueId, out ObjectDeathPendingClaim claim) &&
            string.Equals(claim.ObjId, objId, StringComparison.Ordinal);

        internal bool TryGet(long uniqueId, out ObjectDeathPendingClaim claim) =>
            claims.TryGetValue(uniqueId, out claim);

        // A granted claim that could not run because the same current object
        // had recovered health is retryable; it must not leave a stale grant.
        internal bool RejectGranted(ObjectDeathPendingClaim claim)
        {
            if (claim == null || !claim.Granted)
                return false;
            if (claims.TryGetValue(claim.UniqueId, out ObjectDeathPendingClaim current) &&
                ReferenceEquals(current, claim))
                claims.Remove(claim.UniqueId);
            RememberRetryable(claim);
            return true;
        }

        /// <summary>
        /// Apply the host's decision for one attempt. A decision that names no
        /// pending attempt of the same object state, or a second decision for
        /// a claim already granted, is ignored. A run that arrives after the
        /// claim's deadline is refused, because the host's grant may have
        /// ended, and a loss that names this game itself (its own grant, which
        /// ran out) or no winner is refused too.
        /// </summary>
        internal ObjectDeathClaimResult Decide(
            ulong attempt,
            long uniqueId,
            string objId,
            ObjectDeathOutcome outcome,
            ulong winner,
            ulong revision,
            ulong localSteamId,
            float now,
            out ObjectDeathPendingClaim claim) =>
            Decide(attempt, uniqueId, objId, outcome, winner, revision, null, localSteamId, now, out claim);

        /// <summary>
        /// The host's round deciding a claim of the host's own: as Decide, and
        /// a granted claim keeps the grant its completion settles.
        /// </summary>
        internal ObjectDeathClaimResult DecideLocal(
            ulong attempt,
            long uniqueId,
            string objId,
            ObjectDeathDecision decision,
            ulong localSteamId,
            float now,
            out ObjectDeathPendingClaim claim) =>
            Decide(attempt, uniqueId, objId, decision.Outcome, decision.Winner,
                decision.Grant?.Revision ?? 0UL, decision.Grant,
                localSteamId, now, out claim);

        private ObjectDeathClaimResult Decide(
            ulong attempt,
            long uniqueId,
            string objId,
            ObjectDeathOutcome outcome,
            ulong winner,
            ulong revision,
            ObjectDeathGrant grant,
            ulong localSteamId,
            float now,
            out ObjectDeathPendingClaim claim)
        {
            claim = null;
            if (attempt == 0UL ||
                !claims.TryGetValue(uniqueId, out ObjectDeathPendingClaim pending) ||
                pending.Attempt != attempt || pending.Granted ||
                !string.Equals(pending.ObjId, objId, StringComparison.Ordinal))
                return ObjectDeathClaimResult.Ignored;

            claim = pending;
            bool usable = ObjectDeathArbitrationPolicy.IsUsableTime(now);
            if (outcome == ObjectDeathOutcome.Run && usable && revision != 0UL &&
                !ObjectDeathArbitrationPolicy.IsExpired(now, pending.Deadline))
            {
                pending.MarkGranted(grant, revision);
                return ObjectDeathClaimResult.Granted;
            }

            claims.Remove(uniqueId);
            if (outcome == ObjectDeathOutcome.Lost && winner != 0UL && winner != localSteamId)
            {
                lost.Put(uniqueId, new LostState(objId, usable
                    ? now + ObjectDeathArbitrationPolicy.LostRetrySeconds
                    : float.PositiveInfinity));
                return ObjectDeathClaimResult.Lost;
            }
            RememberRetryable(pending);
            return ObjectDeathClaimResult.Refused;
        }

        /// <summary>
        /// Take every granted claim out, oldest attempt first: those still
        /// inside their deadline into <paramref name="runnable"/>, the others
        /// into <paramref name="refused"/>, retryable.
        /// </summary>
        internal void TakeGranted(
            float now,
            List<ObjectDeathPendingClaim> runnable,
            List<ObjectDeathPendingClaim> refused)
        {
            var granted = new List<ObjectDeathPendingClaim>();
            foreach (ObjectDeathPendingClaim claim in claims.Values)
            {
                if (claim.Granted)
                    granted.Add(claim);
            }
            granted.Sort((left, right) => left.Attempt.CompareTo(right.Attempt));
            bool usable = ObjectDeathArbitrationPolicy.IsUsableTime(now);
            for (int i = 0; i < granted.Count; i++)
            {
                ObjectDeathPendingClaim claim = granted[i];
                claims.Remove(claim.UniqueId);
                if (usable && !ObjectDeathArbitrationPolicy.IsExpired(now, claim.Deadline))
                {
                    runnable?.Add(claim);
                    continue;
                }
                RememberRetryable(claim);
                refused?.Add(claim);
            }
        }

        /// <summary>
        /// Drop every claim past its deadline, answered or not, oldest attempt
        /// first, and leave its state retryable.
        /// </summary>
        internal int Sweep(float now, List<ObjectDeathPendingClaim> expired)
        {
            if (!ObjectDeathArbitrationPolicy.IsUsableTime(now))
                return 0;
            var due = new List<ObjectDeathPendingClaim>();
            foreach (ObjectDeathPendingClaim claim in claims.Values)
            {
                if (ObjectDeathArbitrationPolicy.IsExpired(now, claim.Deadline))
                    due.Add(claim);
            }
            due.Sort((left, right) => left.Attempt.CompareTo(right.Attempt));
            for (int i = 0; i < due.Count; i++)
            {
                claims.Remove(due[i].UniqueId);
                RememberRetryable(due[i]);
                expired?.Add(due[i]);
            }
            return due.Count;
        }

        /// <summary>
        /// Another game's death frame for the same object state: that game
        /// ran the activity, so the state is neither retryable nor waiting but
        /// seen dead until its destroy or replacement, and a claim on it,
        /// granted or not, is dropped. True when a claim was dropped.
        /// </summary>
        internal bool LoseToRemoteDeath(long uniqueId, string objId, out ObjectDeathPendingClaim claim)
        {
            claim = null;
            if (!DeathClaimPolicy.IsValidObjectState(uniqueId, objId))
                return false;
            ForgetState(uniqueId, objId);
            seenDead.Put(uniqueId, objId);
            if (!claims.TryGetValue(uniqueId, out ObjectDeathPendingClaim pending) ||
                !string.Equals(pending.ObjId, objId, StringComparison.Ordinal))
                return false;
            claims.Remove(uniqueId);
            claim = pending;
            return true;
        }

        /// <summary>
        /// A hit on this state may start a new claim: none is pending, and this
        /// game's own claim on it was refused or went unanswered, or lost to a
        /// winner whose destroy, replacement or raised health did not come
        /// within twenty seconds.
        /// </summary>
        internal bool MayClaimAgain(long uniqueId, string objId, float now)
        {
            if (claims.ContainsKey(uniqueId))
                return false;
            if (retryable.TryGet(uniqueId, out string retryObjId) &&
                string.Equals(retryObjId, objId, StringComparison.Ordinal))
                return true;
            return lost.TryGet(uniqueId, out LostState waiting) &&
                string.Equals(waiting.ObjId, objId, StringComparison.Ordinal) &&
                ObjectDeathArbitrationPolicy.IsUsableTime(now) &&
                !(now < waiting.RetryAt);
        }

        // A hit that could not start a claim (the bound was reached) leaves
        // its state retryable, so a later hit may claim it.
        internal bool MarkRetryable(long uniqueId, string objId)
        {
            if (!DeathClaimPolicy.IsValidObjectState(uniqueId, objId) || claims.ContainsKey(uniqueId))
                return false;
            if (lost.TryGet(uniqueId, out _))
                lost.Remove(uniqueId);
            retryable.Put(uniqueId, objId);
            return true;
        }

        // Whether anything of the unique id is pending, retryable, waiting or
        // seen dead.
        internal bool Tracks(long uniqueId) =>
            claims.ContainsKey(uniqueId) || retryable.TryGet(uniqueId, out _) || lost.TryGet(uniqueId, out _) ||
            seenDead.TryGet(uniqueId, out _);

        /// <summary>
        /// After the native destroy or replacement of a captured state: the
        /// claim captured with it, and its retryable or waiting entry, end. A
        /// claim started after the capture is left alone.
        /// </summary>
        internal bool ForgetObjectState(long uniqueId, string objId, ObjectDeathPendingClaim captured)
        {
            bool removed = false;
            if (captured != null &&
                claims.TryGetValue(uniqueId, out ObjectDeathPendingClaim current) &&
                ReferenceEquals(current, captured))
            {
                claims.Remove(uniqueId);
                removed = true;
            }
            bool tracked = retryable.TryGet(uniqueId, out string retryObjId) &&
                string.Equals(retryObjId, objId, StringComparison.Ordinal);
            tracked |= lost.TryGet(uniqueId, out LostState waiting) &&
                string.Equals(waiting.ObjId, objId, StringComparison.Ordinal);
            tracked |= seenDead.TryGet(uniqueId, out string deadObjId) &&
                string.Equals(deadObjId, objId, StringComparison.Ordinal);
            ForgetState(uniqueId, objId);
            return removed || tracked;
        }

        // The object was destroyed or replaced: nothing of its unique id
        // stays pending, retryable, waiting or seen dead.
        internal bool ForgetObject(long uniqueId)
        {
            bool removed = claims.Remove(uniqueId);
            removed |= retryable.Remove(uniqueId);
            removed |= lost.Remove(uniqueId);
            removed |= seenDead.Remove(uniqueId);
            return removed;
        }

        internal void Clear()
        {
            claims.Clear();
            retryable.Clear();
            lost.Clear();
            seenDead.Clear();
        }

        private void RememberRetryable(ObjectDeathPendingClaim claim)
        {
            if (lost.TryGet(claim.UniqueId, out _))
                lost.Remove(claim.UniqueId);
            retryable.Put(claim.UniqueId, claim.ObjId);
        }

        private void ForgetState(long uniqueId, string objId)
        {
            if (retryable.TryGet(uniqueId, out string retryObjId) &&
                string.Equals(retryObjId, objId, StringComparison.Ordinal))
                retryable.Remove(uniqueId);
            if (lost.TryGet(uniqueId, out LostState waiting) &&
                string.Equals(waiting.ObjId, objId, StringComparison.Ordinal))
                lost.Remove(uniqueId);
            if (seenDead.TryGet(uniqueId, out string deadObjId) &&
                string.Equals(deadObjId, objId, StringComparison.Ordinal))
                seenDead.Remove(uniqueId);
        }
    }
}
