using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Answer of one workstation lease call. Zero is the refusal a forgotten
    /// assignment produces, so a default value can never be read as a grant.
    /// Only <see cref="Granted"/>, <see cref="Renewed"/> and
    /// <see cref="Released"/> change the table: after any other answer the
    /// table is exactly what it was before the call.
    /// </summary>
    internal enum WorkstationLeaseOutcome
    {
        /// <summary>Malformed call: null station, incomplete holder, unusable clock, revision or reason.</summary>
        Invalid = 0,

        /// <summary>The station was free; a new lease lifetime with a new revision started.</summary>
        Granted,

        /// <summary>The exact holder already owned the live lease; same revision, later deadline.</summary>
        Renewed,

        /// <summary>A different actor holds the live lease.</summary>
        Busy,

        /// <summary>The call belongs to another session epoch.</summary>
        EpochMismatch,

        /// <summary>The live lease belongs to another incarnation of the same Steam ID.</summary>
        StaleHolder,

        /// <summary>The caller does not hold that lease lifetime.</summary>
        NotHeld,

        /// <summary>The caller's own lease ran past its deadline and its grace is still open.</summary>
        Expired,

        /// <summary>The station's revision space is used up; it can never be leased by this table again.</summary>
        RevisionExhausted,

        /// <summary>A bounded table or a per-actor quota is full.</summary>
        AtCapacity,

        /// <summary>The caller's live lease ended and the station's revision advanced.</summary>
        Released
    }

    /// <summary>
    /// Why a lease lifetime ended. Each value belongs to exactly one entry
    /// point (<see cref="WorkstationLeasePolicy.TryGetReleaseScope"/>), so a
    /// caller cannot relabel one kind of release as another to keep or drop
    /// the completion grace it does not own.
    /// </summary>
    internal enum WorkstationReleaseReason
    {
        None = 0,

        /// <summary>The holder gave the station up; a late completion keeps a short grace.</summary>
        HolderReleased = 1,

        /// <summary>The holder's work finished; nothing remains to complete.</summary>
        Completed,

        /// <summary>No heartbeat arrived before the deadline; a late completion keeps a short grace.</summary>
        Expired,

        /// <summary>The holder's peer was released from the session.</summary>
        PeerReleased,

        /// <summary>The owning scene was replaced.</summary>
        SceneChanged,

        /// <summary>Another world or save was loaded.</summary>
        WorldLoaded,

        /// <summary>The table was rebound to another session epoch.</summary>
        EpochChanged,

        /// <summary>The host observed that the station no longer exists.</summary>
        StationRemoved
    }

    /// <summary>Which entry point may end a lease for a given reason.</summary>
    internal enum WorkstationReleaseScope
    {
        None = 0,

        /// <summary><see cref="WorkstationLeaseTable.TryRelease"/>: the holder proves its own lease.</summary>
        Holder,

        /// <summary><see cref="WorkstationLeaseTable.ExpireDue"/> and the lazy deadline check.</summary>
        Clock,

        /// <summary><see cref="WorkstationLeaseTable.ReleasePeer"/>.</summary>
        Peer,

        /// <summary><see cref="WorkstationLeaseTable.ReleaseAll"/>.</summary>
        TableWide,

        /// <summary><see cref="WorkstationLeaseTable.TryRebindEpoch"/>.</summary>
        Epoch,

        /// <summary><see cref="WorkstationLeaseTable.RemoveStation"/>.</summary>
        Station
    }

    /// <summary>
    /// The actor incarnation that owns a lease: the Steam ID together with the
    /// session and admission generations the phase A character registry issued
    /// for it (<c>CharacterActorContext.SteamId</c>, <c>SessionGeneration</c>,
    /// <c>AdmissionGeneration</c>). A bare Steam ID is not enough: the same
    /// account leaving and rejoining is a different incarnation and must not
    /// inherit what the previous one held. This type only carries the triple;
    /// it never mints or resolves an identity.
    /// </summary>
    internal readonly struct WorkstationHolder : IEquatable<WorkstationHolder>
    {
        internal WorkstationHolder(ulong actorSteamId, ulong sessionGeneration, ulong admissionGeneration)
        {
            ActorSteamId = actorSteamId;
            SessionGeneration = sessionGeneration;
            AdmissionGeneration = admissionGeneration;
        }

        internal ulong ActorSteamId { get; }
        internal ulong SessionGeneration { get; }
        internal ulong AdmissionGeneration { get; }

        /// <summary>The registry never issues a zero generation, so a zero part is an unresolved actor.</summary>
        internal bool IsValid =>
            ActorSteamId != 0UL && SessionGeneration != 0UL && AdmissionGeneration != 0UL;

        /// <summary>Same Steam ID, whatever the incarnation.</summary>
        internal bool IsSameActor(WorkstationHolder other) =>
            ActorSteamId != 0UL && ActorSteamId == other.ActorSteamId;

        public bool Equals(WorkstationHolder other)
        {
            return ActorSteamId == other.ActorSteamId &&
                SessionGeneration == other.SessionGeneration &&
                AdmissionGeneration == other.AdmissionGeneration;
        }

        public override bool Equals(object obj)
        {
            return obj is WorkstationHolder other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = ActorSteamId.GetHashCode();
                hash = (hash * 397) ^ SessionGeneration.GetHashCode();
                hash = (hash * 397) ^ AdmissionGeneration.GetHashCode();
                return hash;
            }
        }

        public static bool operator ==(WorkstationHolder left, WorkstationHolder right) => left.Equals(right);

        public static bool operator !=(WorkstationHolder left, WorkstationHolder right) => !left.Equals(right);
    }

    /// <summary>
    /// One ended lease lifetime, reported to the caller that asked for it so
    /// the owning system can republish the freed station.
    /// </summary>
    internal readonly struct WorkstationLeaseRelease
    {
        internal WorkstationLeaseRelease(
            long stationUniqueId,
            WorkstationHolder holder,
            uint releasedRevision,
            uint stationRevision,
            WorkstationReleaseReason reason)
        {
            StationUniqueId = stationUniqueId;
            Holder = holder;
            ReleasedRevision = releasedRevision;
            StationRevision = stationRevision;
            Reason = reason;
        }

        internal long StationUniqueId { get; }
        internal WorkstationHolder Holder { get; }

        /// <summary>The revision the ended lease was granted under.</summary>
        internal uint ReleasedRevision { get; }

        /// <summary>The station's revision after the release advanced it.</summary>
        internal uint StationRevision { get; }

        internal WorkstationReleaseReason Reason { get; }
    }

    /// <summary>
    /// Bounds and closed classification tables for workstation leases. The
    /// time values mirror what the craft lane uses today so that adopting the
    /// table later does not silently change how long a station stays locked.
    /// </summary>
    internal static class WorkstationLeasePolicy
    {
        // A lease without a heartbeat ends after this long. Mirrors the craft
        // lane's station lease so adoption keeps the same lock duration. The live
        // counterpart is CraftSync.StationLeaseSeconds, used by DecideLeaseRequest
        // for the grant deadline; WorkstationLeaseTests pins both values.
        internal const float LeaseSeconds = 12f;

        /// <summary>
        /// Gives a client a conservative local deadline derived from when it sent the lease request. The host
        /// cannot grant before that send time, so this never outlives the host's corresponding lease even when
        /// the host and client clocks have different origins or the answer is delayed.
        /// </summary>
        internal static bool TryGetSendBoundedDeadline(float requestSentAt, out float deadline)
        {
            deadline = 0f;
            if (!IsFinite(requestSentAt))
                return false;
            float candidate = requestSentAt + LeaseSeconds;
            if (!IsFinite(candidate) || candidate <= requestSentAt)
                return false;
            deadline = candidate;
            return true;
        }

        /// <summary>A lease is usable only strictly before its deadline.</summary>
        internal static bool IsBeforeDeadline(float now, float deadline) =>
            IsFinite(now) && IsFinite(deadline) && now < deadline;

        // How long a holder that released or timed out may still deliver the
        // completion of that exact lifetime, provided nobody took the station.
        internal const float ReleasedGraceSeconds = 30f;

        // Revision high-water marks, one per station ever leased. Mirrors the
        // craft lane's identity table bound.
        internal const int MaxTrackedStations = 16384;

        // The largest supported session is a host and three clients.
        internal const int MaxSupportedActors = 4;

        // Live leases are far fewer than stations ever leased. A full table
        // refuses new stations; it never evicts someone's live lease.
        internal const int MaxLiveLeases = 256;

        // One actor may fill only its share, so a single peer asking for
        // every station cannot leave the other players without a slot.
        internal const int MaxLeasesPerActor = MaxLiveLeases / MaxSupportedActors;

        internal const int MaxReleasedRecords = 256;

        // Past its share an actor replaces its own oldest grace record, never
        // another player's.
        internal const int MaxReleasedRecordsPerActor = MaxReleasedRecords / MaxSupportedActors;

        internal static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        /// <summary>
        /// Zero is unversioned legacy work and the maximum is the exhausted
        /// tombstone; neither ever names a granted lease.
        /// </summary>
        internal static bool IsGrantableRevision(uint revision) =>
            revision != 0U && revision != uint.MaxValue;

        /// <summary>Saturating step: the tombstone is a fixed point and never wraps to zero.</summary>
        internal static uint NextRevision(uint revision) =>
            revision < uint.MaxValue ? revision + 1U : uint.MaxValue;

        /// <summary>
        /// The one entry point that may end a lease for <paramref name="reason"/>.
        /// An unlisted value is refused instead of being treated as some default.
        /// </summary>
        internal static bool TryGetReleaseScope(WorkstationReleaseReason reason, out WorkstationReleaseScope scope)
        {
            switch (reason)
            {
                case WorkstationReleaseReason.HolderReleased:
                case WorkstationReleaseReason.Completed:
                    scope = WorkstationReleaseScope.Holder;
                    return true;
                case WorkstationReleaseReason.Expired:
                    scope = WorkstationReleaseScope.Clock;
                    return true;
                case WorkstationReleaseReason.PeerReleased:
                    scope = WorkstationReleaseScope.Peer;
                    return true;
                case WorkstationReleaseReason.SceneChanged:
                case WorkstationReleaseReason.WorldLoaded:
                    scope = WorkstationReleaseScope.TableWide;
                    return true;
                case WorkstationReleaseReason.EpochChanged:
                    scope = WorkstationReleaseScope.Epoch;
                    return true;
                case WorkstationReleaseReason.StationRemoved:
                    scope = WorkstationReleaseScope.Station;
                    return true;
                default:
                    scope = WorkstationReleaseScope.None;
                    return false;
            }
        }

        /// <summary>
        /// Only a release the holder may still have work in flight for keeps a
        /// grace record. A finished operation has nothing left to deliver, and
        /// a departed peer, a replaced scene, world or epoch and a removed
        /// station must not leave an allowance behind for whoever comes next.
        /// </summary>
        internal static bool LeavesReleasedEvidence(WorkstationReleaseReason reason)
        {
            switch (reason)
            {
                case WorkstationReleaseReason.HolderReleased:
                case WorkstationReleaseReason.Expired:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Fixed diagnostic code; never built from peer-supplied text.</summary>
        internal static string Describe(WorkstationLeaseOutcome outcome)
        {
            switch (outcome)
            {
                case WorkstationLeaseOutcome.Granted: return "granted";
                case WorkstationLeaseOutcome.Renewed: return "renewed";
                case WorkstationLeaseOutcome.Busy: return "busy";
                case WorkstationLeaseOutcome.EpochMismatch: return "epoch_mismatch";
                case WorkstationLeaseOutcome.StaleHolder: return "stale_holder";
                case WorkstationLeaseOutcome.NotHeld: return "not_held";
                case WorkstationLeaseOutcome.Expired: return "expired";
                case WorkstationLeaseOutcome.RevisionExhausted: return "revision_exhausted";
                case WorkstationLeaseOutcome.AtCapacity: return "at_capacity";
                case WorkstationLeaseOutcome.Released: return "released";
                default: return "invalid";
            }
        }

        /// <summary>Fixed diagnostic code; never built from peer-supplied text.</summary>
        internal static string Describe(WorkstationReleaseReason reason)
        {
            switch (reason)
            {
                case WorkstationReleaseReason.HolderReleased: return "holder_released";
                case WorkstationReleaseReason.Completed: return "completed";
                case WorkstationReleaseReason.Expired: return "expired";
                case WorkstationReleaseReason.PeerReleased: return "peer_released";
                case WorkstationReleaseReason.SceneChanged: return "scene_changed";
                case WorkstationReleaseReason.WorldLoaded: return "world_loaded";
                case WorkstationReleaseReason.EpochChanged: return "epoch_changed";
                case WorkstationReleaseReason.StationRemoved: return "station_removed";
                default: return "none";
            }
        }
    }

    /// <summary>
    /// The host's book of who may operate which workstation. At most one actor
    /// incarnation holds a station; the lease ends by an explicit release, by
    /// its deadline, or by one of the typed session events, and every ending
    /// advances the station's revision so that no message from an earlier
    /// lifetime can match a later one.
    ///
    /// The table is pure state: no Unity, no sockets, no clock of its own and
    /// no threads. The single owner passes its current time into every call
    /// and must already have resolved the station and the acting peer; the
    /// table never learns a station id or an actor from unvalidated input by
    /// itself. A deadline is evaluated against the time passed in, so every
    /// answer about one station is the same whether or not
    /// <see cref="ExpireDue"/> ran first, with two deliberate exceptions that
    /// both follow from bounds counting what is stored. Lease capacity counts
    /// stored leases, so a lapsed lease keeps its slot until it is swept or
    /// its own station is granted again. The grace bounds count stored grace
    /// records, and a lapsed lease that was not swept yet stands for its
    /// grace record without being one: until the sweep an actor may be
    /// honoured for up to its share of grace records plus its share of lapsed
    /// leases, and the sweep then applies the grace bounds, which can drop
    /// that actor's own oldest allowances or, in a full grace table, the new
    /// one. Either way only an allowance is lost.
    ///
    /// Preconditions the table relies on and does not enforce. The time
    /// passed in must never decrease from one call to the next: a lapsed
    /// lease is recognised by comparing its deadline with that time, so an
    /// earlier time would show a lease that had already been answered as
    /// ended, and its revision, as live again. A list passed in to receive
    /// endings must be a passive, growable list such as a plain
    /// <see cref="List{T}"/>: it must not call back into the table and its
    /// Add must not throw, because endings are appended while the sweep is
    /// still in progress.
    /// </summary>
    internal sealed class WorkstationLeaseTable
    {
        private sealed class Lease
        {
            internal WorkstationHolder Holder;
            internal uint Revision;
            internal float ExpiresAt;
            internal bool GraceConsumed;
        }

        private sealed class ReleasedRecord
        {
            internal WorkstationHolder Holder;
            internal uint Revision;
            internal WorkstationReleaseReason Reason;
            internal float HonouredUntil;
        }

        private readonly Dictionary<long, Lease> leases = new Dictionary<long, Lease>();
        private readonly Dictionary<long, ReleasedRecord> releasedRecords =
            new Dictionary<long, ReleasedRecord>();
        private readonly Dictionary<long, uint> revisions = new Dictionary<long, uint>();
        private readonly List<long> scratch = new List<long>();
        private ulong sessionEpoch;

        /// <summary>
        /// A table bound to epoch zero is unbound: it refuses every lease call
        /// until <see cref="TryRebindEpoch"/> gives it a real epoch.
        /// </summary>
        internal WorkstationLeaseTable(ulong sessionEpoch)
        {
            this.sessionEpoch = sessionEpoch;
        }

        internal ulong SessionEpoch => sessionEpoch;

        /// <summary>Stored leases, including lapsed ones that have not been swept yet.</summary>
        internal int LiveLeaseCount => leases.Count;

        /// <summary>Stored grace records, including ones whose window has closed but were not pruned yet.</summary>
        internal int ReleasedRecordCount => releasedRecords.Count;

        /// <summary>Stations that have ever been leased or given a revision floor.</summary>
        internal int TrackedStationCount => revisions.Count;

        /// <summary>
        /// Lease the station to <paramref name="holder"/>, or keep the lease it
        /// already has. The first valid request wins; every other actor is
        /// told <see cref="WorkstationLeaseOutcome.Busy"/> until the lease is
        /// released or its deadline passes, and another incarnation of the
        /// holder's own Steam ID is told
        /// <see cref="WorkstationLeaseOutcome.StaleHolder"/> rather than being
        /// handed the lease. <paramref name="revision"/> is zero unless the
        /// answer is Granted or Renewed.
        /// </summary>
        internal WorkstationLeaseOutcome TryAcquire(
            ulong epoch,
            long stationUniqueId,
            WorkstationHolder holder,
            float now,
            out uint revision)
        {
            revision = 0U;
            if (!IsValidCall(epoch, stationUniqueId, holder, now) || !TryComputeDeadline(now, out float deadline))
                return WorkstationLeaseOutcome.Invalid;
            if (epoch != sessionEpoch)
                return WorkstationLeaseOutcome.EpochMismatch;

            leases.TryGetValue(stationUniqueId, out Lease lease);
            bool lapsed = lease != null && now >= lease.ExpiresAt;
            if (lease != null && !lapsed)
            {
                if (lease.Holder.Equals(holder))
                {
                    if (deadline > lease.ExpiresAt)
                        lease.ExpiresAt = deadline;
                    revision = lease.Revision;
                    return WorkstationLeaseOutcome.Renewed;
                }

                return lease.Holder.IsSameActor(holder)
                    ? WorkstationLeaseOutcome.StaleHolder
                    : WorkstationLeaseOutcome.Busy;
            }

            // Every refusal below is decided before anything is written, so a
            // refused request leaves the lapsed lease for the sweep to report.
            bool known = revisions.TryGetValue(stationUniqueId, out uint current);
            if (!known && revisions.Count >= WorkstationLeasePolicy.MaxTrackedStations)
                return WorkstationLeaseOutcome.AtCapacity;

            // A lapsed lease ends first and advances the revision on its own,
            // exactly as the sweep would have done before this grant.
            uint settled = lapsed ? WorkstationLeasePolicy.NextRevision(lease.Revision) : current;
            uint granted = WorkstationLeasePolicy.NextRevision(settled);
            if (granted == uint.MaxValue)
                return WorkstationLeaseOutcome.RevisionExhausted;

            if (!lapsed && leases.Count >= WorkstationLeasePolicy.MaxLiveLeases)
                return WorkstationLeaseOutcome.AtCapacity;
            if (CountLeases(holder.ActorSteamId, stationUniqueId) >= WorkstationLeasePolicy.MaxLeasesPerActor)
                return WorkstationLeaseOutcome.AtCapacity;

            // A successor ends the predecessor's grace, including the holder's
            // own. This is the only place that has to: a station never has a
            // lease and a grace record at the same time.
            releasedRecords.Remove(stationUniqueId);
            if (lease == null)
            {
                lease = new Lease();
                leases.Add(stationUniqueId, lease);
            }

            lease.Holder = holder;
            lease.Revision = granted;
            lease.ExpiresAt = deadline;
            lease.GraceConsumed = false;
            revisions[stationUniqueId] = granted;
            revision = granted;
            return WorkstationLeaseOutcome.Granted;
        }

        /// <summary>
        /// Heartbeat for a lease the caller holds. Only the exact incarnation
        /// and the exact revision extend the deadline; the deadline never
        /// moves backwards.
        /// </summary>
        internal WorkstationLeaseOutcome TryRenew(
            ulong epoch,
            long stationUniqueId,
            WorkstationHolder holder,
            uint revision,
            float now)
        {
            if (!IsValidCall(epoch, stationUniqueId, holder, now) ||
                !WorkstationLeasePolicy.IsGrantableRevision(revision) ||
                !TryComputeDeadline(now, out float deadline))
            {
                return WorkstationLeaseOutcome.Invalid;
            }

            if (epoch != sessionEpoch)
                return WorkstationLeaseOutcome.EpochMismatch;
            if (!TryFindHeld(stationUniqueId, holder, revision, now, out Lease lease, out WorkstationLeaseOutcome refusal))
                return refusal;

            if (deadline > lease.ExpiresAt)
                lease.ExpiresAt = deadline;
            return WorkstationLeaseOutcome.Renewed;
        }

        /// <summary>
        /// The holder ends its own lease. Only the two holder reasons are
        /// accepted here; a release caused by the clock, a departed peer, a
        /// replaced scene, world or epoch, or a removed station has its own
        /// entry point and is never taken on a peer's word.
        /// </summary>
        internal WorkstationLeaseOutcome TryRelease(
            ulong epoch,
            long stationUniqueId,
            WorkstationHolder holder,
            uint revision,
            WorkstationReleaseReason reason,
            float now)
        {
            if (!IsValidCall(epoch, stationUniqueId, holder, now) ||
                !WorkstationLeasePolicy.IsGrantableRevision(revision) ||
                !WorkstationLeasePolicy.TryGetReleaseScope(reason, out WorkstationReleaseScope scope) ||
                scope != WorkstationReleaseScope.Holder)
            {
                return WorkstationLeaseOutcome.Invalid;
            }

            if (epoch != sessionEpoch)
                return WorkstationLeaseOutcome.EpochMismatch;
            if (!TryFindHeld(stationUniqueId, holder, revision, now, out Lease lease, out WorkstationLeaseOutcome refusal))
                return refusal;

            Retire(stationUniqueId, lease, reason, now + WorkstationLeasePolicy.ReleasedGraceSeconds, now, true, null);
            return WorkstationLeaseOutcome.Released;
        }

        /// <summary>
        /// True only while this exact incarnation holds this exact lease
        /// lifetime and its deadline has not passed.
        /// </summary>
        internal bool IsHeldBy(
            ulong epoch,
            long stationUniqueId,
            WorkstationHolder holder,
            uint revision,
            float now)
        {
            return IsValidCall(epoch, stationUniqueId, holder, now) &&
                epoch == sessionEpoch &&
                WorkstationLeasePolicy.IsGrantableRevision(revision) &&
                leases.TryGetValue(stationUniqueId, out Lease lease) &&
                now < lease.ExpiresAt &&
                lease.Holder.Equals(holder) &&
                lease.Revision == revision;
        }

        /// <summary>Who holds the station now, for a busy notice. A lapsed lease has no holder.</summary>
        internal bool TryGetHolder(long stationUniqueId, float now, out WorkstationHolder holder, out uint revision)
        {
            holder = default(WorkstationHolder);
            revision = 0U;
            if (stationUniqueId <= 0L || !WorkstationLeasePolicy.IsFinite(now) ||
                !leases.TryGetValue(stationUniqueId, out Lease lease) ||
                now >= lease.ExpiresAt)
            {
                return false;
            }

            holder = lease.Holder;
            revision = lease.Revision;
            return true;
        }

        /// <summary>The stored deadline of the station's lease, lapsed or not.</summary>
        internal bool TryGetExpiry(long stationUniqueId, out float expiresAt)
        {
            expiresAt = 0f;
            if (!leases.TryGetValue(stationUniqueId, out Lease lease))
                return false;
            expiresAt = lease.ExpiresAt;
            return true;
        }

        /// <summary>
        /// The station's revision as of <paramref name="now"/>: a lapsed lease
        /// has already advanced it, swept or not. False for a station that was
        /// never leased.
        /// </summary>
        internal bool TryGetRevision(long stationUniqueId, float now, out uint revision)
        {
            revision = 0U;
            if (stationUniqueId <= 0L || !WorkstationLeasePolicy.IsFinite(now) ||
                !revisions.TryGetValue(stationUniqueId, out uint stored))
            {
                return false;
            }

            revision = leases.TryGetValue(stationUniqueId, out Lease lease) && now >= lease.ExpiresAt
                ? WorkstationLeasePolicy.NextRevision(lease.Revision)
                : stored;
            return true;
        }

        /// <summary>Stored leases held by any incarnation of this Steam ID.</summary>
        internal int CountLeasesHeldBy(ulong actorSteamId)
        {
            return actorSteamId == 0UL ? 0 : CountLeases(actorSteamId, 0L);
        }

        /// <summary>
        /// True while the exact incarnation that released or timed out on this
        /// exact lifetime may still deliver its completion: inside the grace
        /// window and only while nobody has been granted the station since.
        /// This is a compatibility allowance for work already in flight, not a
        /// receipt; call <see cref="TryConsumeReleased"/> when it is used.
        /// </summary>
        internal bool WasRecentlyReleasedBy(
            ulong epoch,
            long stationUniqueId,
            WorkstationHolder holder,
            uint revision,
            float now)
        {
            return IsValidCall(epoch, stationUniqueId, holder, now) &&
                epoch == sessionEpoch &&
                WorkstationLeasePolicy.IsGrantableRevision(revision) &&
                TryGetReleasedView(
                    stationUniqueId,
                    now,
                    out WorkstationHolder releasedHolder,
                    out uint releasedRevision,
                    out WorkstationReleaseReason reason) &&
                WorkstationLeasePolicy.LeavesReleasedEvidence(reason) &&
                releasedHolder.Equals(holder) &&
                releasedRevision == revision;
        }

        /// <summary>
        /// Spend the grace of one released lifetime. True exactly once, so one
        /// late completion cannot be applied twice under the same allowance.
        /// </summary>
        internal bool TryConsumeReleased(
            ulong epoch,
            long stationUniqueId,
            WorkstationHolder holder,
            uint revision,
            float now)
        {
            if (!WasRecentlyReleasedBy(epoch, stationUniqueId, holder, revision, now))
                return false;

            // A lapsed lease that was not swept yet is its own grace record.
            // Mark it spent and leave the lease for the sweep to report.
            if (leases.TryGetValue(stationUniqueId, out Lease lease))
                lease.GraceConsumed = true;
            else
                releasedRecords.Remove(stationUniqueId);
            return true;
        }

        /// <summary>
        /// A peer was released from the session: end every lease held by any
        /// incarnation of that Steam ID and drop every grace record it left,
        /// so a rejoin starts with nothing of the previous incarnation.
        /// A lease that had already lapsed is reported as expired. Returns
        /// the number of leases ended.
        /// </summary>
        internal int ReleasePeer(ulong actorSteamId, float now, IList<WorkstationLeaseRelease> released)
        {
            if (actorSteamId == 0UL)
                return 0;

            scratch.Clear();
            foreach (KeyValuePair<long, Lease> pair in leases)
            {
                if (pair.Value.Holder.ActorSteamId == actorSteamId)
                    scratch.Add(pair.Key);
            }

            scratch.Sort();
            int count = scratch.Count;
            for (int i = 0; i < count; i++)
            {
                long stationUniqueId = scratch[i];
                Lease lease = leases[stationUniqueId];
                Retire(
                    stationUniqueId,
                    lease,
                    IsLapsed(lease, now) ? WorkstationReleaseReason.Expired : WorkstationReleaseReason.PeerReleased,
                    0f,
                    now,
                    false,
                    released);
            }

            scratch.Clear();
            foreach (KeyValuePair<long, ReleasedRecord> pair in releasedRecords)
            {
                if (pair.Value.Holder.ActorSteamId == actorSteamId)
                    scratch.Add(pair.Key);
            }

            for (int i = 0; i < scratch.Count; i++)
                releasedRecords.Remove(scratch[i]);
            scratch.Clear();
            return count;
        }

        /// <summary>
        /// The scene was replaced or another world was loaded: end every lease
        /// and drop every grace record. Revision high-water marks survive, so
        /// a lifetime from before the boundary can never match one after it.
        /// False, with nothing changed, for a reason that is not table-wide.
        /// </summary>
        internal bool ReleaseAll(WorkstationReleaseReason reason, IList<WorkstationLeaseRelease> released)
        {
            if (!WorkstationLeasePolicy.TryGetReleaseScope(reason, out WorkstationReleaseScope scope) ||
                scope != WorkstationReleaseScope.TableWide)
            {
                return false;
            }

            RetireEverything(reason, released);
            return true;
        }

        /// <summary>
        /// Ends every lease whose deadline has passed and prunes grace records
        /// whose window has closed. The grace of an expired lease is measured
        /// from its deadline, not from when the sweep happened to run, so a
        /// late sweep cannot lengthen it. Returns the number of leases ended.
        /// </summary>
        internal int ExpireDue(float now, IList<WorkstationLeaseRelease> expired)
        {
            if (!WorkstationLeasePolicy.IsFinite(now))
                return 0;

            scratch.Clear();
            foreach (KeyValuePair<long, Lease> pair in leases)
            {
                if (now >= pair.Value.ExpiresAt)
                    scratch.Add(pair.Key);
            }

            scratch.Sort();
            int count = scratch.Count;
            for (int i = 0; i < count; i++)
            {
                long stationUniqueId = scratch[i];
                Lease lease = leases[stationUniqueId];
                Retire(
                    stationUniqueId,
                    lease,
                    WorkstationReleaseReason.Expired,
                    lease.ExpiresAt + WorkstationLeasePolicy.ReleasedGraceSeconds,
                    now,
                    true,
                    expired);
            }

            scratch.Clear();
            PruneReleased(now);
            return count;
        }

        /// <summary>
        /// Moves the table to another session epoch. Every lease ends, every
        /// grace record is dropped and calls stamped with the previous epoch
        /// are refused from now on. Revision high-water marks are kept. False,
        /// with nothing changed, for the null epoch or the current one.
        /// </summary>
        internal bool TryRebindEpoch(ulong newEpoch, IList<WorkstationLeaseRelease> released)
        {
            if (newEpoch == 0UL || newEpoch == sessionEpoch)
                return false;

            RetireEverything(WorkstationReleaseReason.EpochChanged, released);
            sessionEpoch = newEpoch;
            return true;
        }

        /// <summary>
        /// The host observed that the station is gone. Its lease ends and its
        /// grace record is dropped; the revision high-water mark stays, so a
        /// later object reusing the id continues above it and inherits
        /// nothing. True when a lease was ended.
        /// </summary>
        internal bool RemoveStation(long stationUniqueId, float now, IList<WorkstationLeaseRelease> released)
        {
            if (stationUniqueId <= 0L)
                return false;

            releasedRecords.Remove(stationUniqueId);
            if (!leases.TryGetValue(stationUniqueId, out Lease lease))
                return false;

            Retire(
                stationUniqueId,
                lease,
                IsLapsed(lease, now) ? WorkstationReleaseReason.Expired : WorkstationReleaseReason.StationRemoved,
                0f,
                now,
                false,
                released);
            return true;
        }

        /// <summary>
        /// Raises a station's revision high-water mark to at least
        /// <paramref name="revision"/>, for an owner that carries marks over
        /// from an identity table it already retained. It never lowers a mark,
        /// never touches a station that has a stored lease, and ends any grace
        /// record of the lifetime it steps over.
        /// </summary>
        internal bool TryAdoptRevisionFloor(long stationUniqueId, uint revision)
        {
            if (stationUniqueId <= 0L || revision == 0U)
                return false;

            bool known = revisions.TryGetValue(stationUniqueId, out uint current);
            if (known && current >= revision)
                return true;
            if (leases.ContainsKey(stationUniqueId))
                return false;
            if (!known && revisions.Count >= WorkstationLeasePolicy.MaxTrackedStations)
                return false;

            revisions[stationUniqueId] = revision;
            releasedRecords.Remove(stationUniqueId);
            return true;
        }

        private static bool IsValidCall(ulong epoch, long stationUniqueId, WorkstationHolder holder, float now)
        {
            return epoch != 0UL && stationUniqueId > 0L && holder.IsValid && WorkstationLeasePolicy.IsFinite(now);
        }

        // A clock so large that adding the lease length no longer moves it
        // cannot express a deadline; refuse instead of granting a lease that
        // is already over or never ends.
        private static bool TryComputeDeadline(float now, out float deadline)
        {
            deadline = now + WorkstationLeasePolicy.LeaseSeconds;
            return WorkstationLeasePolicy.IsFinite(deadline) && deadline > now;
        }

        private static bool IsLapsed(Lease lease, float now)
        {
            return WorkstationLeasePolicy.IsFinite(now) && now >= lease.ExpiresAt;
        }

        // True with the caller's live lease, or false with the refusal. A
        // lapsed lease is not held by anyone: its exact former holder learns
        // that it expired while the grace is open, everyone else that they do
        // not hold it.
        private bool TryFindHeld(
            long stationUniqueId,
            WorkstationHolder holder,
            uint revision,
            float now,
            out Lease held,
            out WorkstationLeaseOutcome refusal)
        {
            held = null;
            refusal = WorkstationLeaseOutcome.NotHeld;
            if (leases.TryGetValue(stationUniqueId, out Lease lease) && now < lease.ExpiresAt)
            {
                if (lease.Holder.Equals(holder))
                {
                    if (lease.Revision != revision)
                        return false;
                    held = lease;
                    return true;
                }

                if (lease.Holder.IsSameActor(holder))
                    refusal = WorkstationLeaseOutcome.StaleHolder;
                return false;
            }

            if (TryGetReleasedView(
                    stationUniqueId,
                    now,
                    out WorkstationHolder releasedHolder,
                    out uint releasedRevision,
                    out WorkstationReleaseReason reason) &&
                reason == WorkstationReleaseReason.Expired &&
                releasedHolder.Equals(holder) &&
                releasedRevision == revision)
            {
                refusal = WorkstationLeaseOutcome.Expired;
            }

            return false;
        }

        // The grace record of the station as of now. A lapsed lease that was
        // not swept yet stands for the record the sweep would have written,
        // with the same window, so both paths answer identically.
        private bool TryGetReleasedView(
            long stationUniqueId,
            float now,
            out WorkstationHolder holder,
            out uint revision,
            out WorkstationReleaseReason reason)
        {
            holder = default(WorkstationHolder);
            revision = 0U;
            reason = WorkstationReleaseReason.None;
            if (leases.TryGetValue(stationUniqueId, out Lease lease))
            {
                if (now < lease.ExpiresAt || lease.GraceConsumed ||
                    now > lease.ExpiresAt + WorkstationLeasePolicy.ReleasedGraceSeconds)
                {
                    return false;
                }

                holder = lease.Holder;
                revision = lease.Revision;
                reason = WorkstationReleaseReason.Expired;
                return true;
            }

            if (!releasedRecords.TryGetValue(stationUniqueId, out ReleasedRecord record) ||
                now > record.HonouredUntil)
            {
                return false;
            }

            holder = record.Holder;
            revision = record.Revision;
            reason = record.Reason;
            return true;
        }

        // The single place a lease lifetime ends. Every ending, whatever the
        // reason, removes the holder and advances the revision exactly once.
        private void Retire(
            long stationUniqueId,
            Lease lease,
            WorkstationReleaseReason reason,
            float honouredUntil,
            float now,
            bool keepGrace,
            IList<WorkstationLeaseRelease> sink)
        {
            uint next = WorkstationLeasePolicy.NextRevision(lease.Revision);
            leases.Remove(stationUniqueId);
            revisions[stationUniqueId] = next;
            if (keepGrace && !lease.GraceConsumed && WorkstationLeasePolicy.LeavesReleasedEvidence(reason))
                StoreReleased(stationUniqueId, lease.Holder, lease.Revision, reason, honouredUntil, now);
            if (sink != null)
                sink.Add(new WorkstationLeaseRelease(stationUniqueId, lease.Holder, lease.Revision, next, reason));
        }

        private void RetireEverything(WorkstationReleaseReason reason, IList<WorkstationLeaseRelease> sink)
        {
            scratch.Clear();
            foreach (KeyValuePair<long, Lease> pair in leases)
                scratch.Add(pair.Key);

            scratch.Sort();
            for (int i = 0; i < scratch.Count; i++)
            {
                long stationUniqueId = scratch[i];
                Retire(stationUniqueId, leases[stationUniqueId], reason, 0f, 0f, false, sink);
            }

            scratch.Clear();
            releasedRecords.Clear();
        }

        // Losing a grace record only removes an allowance, so every bound
        // here resolves by dropping one: an actor past its share loses its own
        // oldest record, and a full table drops the new record rather than
        // someone else's.
        private void StoreReleased(
            long stationUniqueId,
            WorkstationHolder holder,
            uint revision,
            WorkstationReleaseReason reason,
            float honouredUntil,
            float now)
        {
            if (!WorkstationLeasePolicy.IsFinite(honouredUntil) || now > honouredUntil)
                return;

            if (releasedRecords.Count >= WorkstationLeasePolicy.MaxReleasedRecordsPerActor)
                PruneReleased(now);

            while (CountReleased(holder.ActorSteamId, out long oldest) >=
                   WorkstationLeasePolicy.MaxReleasedRecordsPerActor)
            {
                releasedRecords.Remove(oldest);
            }

            if (releasedRecords.Count >= WorkstationLeasePolicy.MaxReleasedRecords)
                return;

            releasedRecords[stationUniqueId] = new ReleasedRecord
            {
                Holder = holder,
                Revision = revision,
                Reason = reason,
                HonouredUntil = honouredUntil
            };
        }

        private void PruneReleased(float now)
        {
            if (releasedRecords.Count == 0)
                return;

            List<long> closed = null;
            foreach (KeyValuePair<long, ReleasedRecord> pair in releasedRecords)
            {
                if (now > pair.Value.HonouredUntil)
                {
                    if (closed == null)
                        closed = new List<long>();
                    closed.Add(pair.Key);
                }
            }

            if (closed == null)
                return;

            for (int i = 0; i < closed.Count; i++)
                releasedRecords.Remove(closed[i]);
        }

        private int CountLeases(ulong actorSteamId, long exceptStationUniqueId)
        {
            int count = 0;
            foreach (KeyValuePair<long, Lease> pair in leases)
            {
                if (pair.Key != exceptStationUniqueId && pair.Value.Holder.ActorSteamId == actorSteamId)
                    count++;
            }

            return count;
        }

        // Counts the actor's grace records and names the one that closes
        // first; ties resolve to the lowest station id so the choice does not
        // depend on dictionary order.
        private int CountReleased(ulong actorSteamId, out long oldestStationUniqueId)
        {
            int count = 0;
            oldestStationUniqueId = 0L;
            float oldestUntil = 0f;
            foreach (KeyValuePair<long, ReleasedRecord> pair in releasedRecords)
            {
                if (pair.Value.Holder.ActorSteamId != actorSteamId)
                    continue;

                if (count == 0 || pair.Value.HonouredUntil < oldestUntil ||
                    (pair.Value.HonouredUntil == oldestUntil && pair.Key < oldestStationUniqueId))
                {
                    oldestUntil = pair.Value.HonouredUntil;
                    oldestStationUniqueId = pair.Key;
                }

                count++;
            }

            return count;
        }
    }
}
