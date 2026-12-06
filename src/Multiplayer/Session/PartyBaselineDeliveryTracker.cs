using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Bounded retry schedule for delivering one canonical party baseline to an
    /// active member. Each episode allows the reviewed notice count at the reviewed
    /// notice cadence; when an episode is spent the schedule waits a reviewed
    /// refresh interval and starts one more episode. After the bounded number of
    /// episodes the member stays unconfirmed and the caller must not keep sending.
    ///
    /// A re-enrolled member gets a fresh schedule through <see cref="Reset"/>. The
    /// tracker reads no clock: every call takes the caller's current seconds, so a
    /// paused game cannot manufacture or hide a retry. It is bounded to the active
    /// party and never grows from anything a peer sends.
    /// </summary>
    public sealed class PartyBaselineDeliveryTracker
    {
        private sealed class Episode
        {
            internal int Attempts;
            internal int Episodes;
            internal float NextAt;
            internal float RefreshAt;
            internal bool Exhausted;
            internal bool InFlight;
        }

        /// <summary>One callback-bound send reservation for an exact tracker row.</summary>
        public sealed class AttemptReservation
        {
            internal PartyBaselineDeliveryTracker Owner;
            internal ulong ActorSteamId;
            internal object Episode;
            internal int PriorAttempts;
            internal int PriorEpisodes;
            internal float PriorNextAt;
            internal float PriorRefreshAt;
            internal bool PriorExhausted;
            internal bool Completed;
        }

        private readonly Dictionary<ulong, Episode> entries =
            new Dictionary<ulong, Episode>();
        private readonly int capacity;

        /// <summary>Create a tracker for the reviewed active-party capacity.</summary>
        public PartyBaselineDeliveryTracker()
            : this(PartyCheckpointLoadPolicy.MaxActiveMembers)
        {
        }

        /// <summary>Create a tracker with an explicit positive capacity.</summary>
        public PartyBaselineDeliveryTracker(int maxTrackedMembers)
        {
            if (maxTrackedMembers < 1 ||
                maxTrackedMembers > PartyCheckpointLoadPolicy.MaxActiveMembers)
                throw new ArgumentOutOfRangeException(nameof(maxTrackedMembers));
            capacity = maxTrackedMembers;
        }

        /// <summary>How many members currently have a delivery schedule.</summary>
        public int Count => entries.Count;

        /// <summary>
        /// Ask whether one member is due for another baseline now. False means the
        /// member is not tracked, the schedule is exhausted, the tracker is full, or
        /// the reading is unusable. A due check does not reserve or advance an attempt.
        /// </summary>
        public bool TryTake(ulong actorSteamId, float nowSeconds, out bool due)
        {
            due = false;
            if (actorSteamId == 0UL ||
                !BaselineConvergencePolicy.IsFiniteSeconds(nowSeconds) ||
                nowSeconds < 0f)
                return false;
            if (!entries.TryGetValue(actorSteamId, out Episode episode))
            {
                if (entries.Count >= capacity) return false;
                episode = new Episode();
                entries[actorSteamId] = episode;
            }
            if (episode.Exhausted) return false;
            if (episode.InFlight) return true;

            if (episode.Attempts < PartyConvergencePolicy.MaxHeadNotices)
            {
                if (nowSeconds < episode.NextAt) return true;
                due = true;
                return true;
            }

            if (episode.Episodes + 1 >= PartyConvergencePolicy.BaselineRefreshEpisodes)
            {
                episode.Exhausted = true;
                return false;
            }
            if (nowSeconds < episode.RefreshAt) return true;
            due = true;
            return true;
        }

        /// <summary>
        /// Reserve a due attempt across a callback-capable send. The reservation is
        /// tied to the exact row object, so a reset or new transaction cannot charge
        /// its successor. Complete it with <paramref name="authorized"/> after the
        /// transport callback: a transport refusal after authorization still consumes
        /// an attempt, while a stale admission does not.
        /// </summary>
        public bool TryReserveAttempt(ulong actorSteamId, float nowSeconds,
            out bool due, out AttemptReservation reservation)
        {
            due = false;
            reservation = null;
            if (actorSteamId == 0UL ||
                !BaselineConvergencePolicy.IsFiniteSeconds(nowSeconds) ||
                nowSeconds < 0f)
                return false;
            if (!entries.TryGetValue(actorSteamId, out Episode episode))
            {
                if (entries.Count >= capacity) return false;
                episode = new Episode();
                entries[actorSteamId] = episode;
            }
            if (episode.InFlight) return true;
            int priorAttempts = episode.Attempts;
            int priorEpisodes = episode.Episodes;
            float priorNextAt = episode.NextAt;
            float priorRefreshAt = episode.RefreshAt;
            bool priorExhausted = episode.Exhausted;
            if (!TryTake(actorSteamId, nowSeconds, out due) || !due)
                return !due && !episode.Exhausted;
            episode.InFlight = true;
            reservation = new AttemptReservation
            {
                Owner = this,
                ActorSteamId = actorSteamId,
                Episode = episode,
                PriorAttempts = priorAttempts,
                PriorEpisodes = priorEpisodes,
                PriorNextAt = priorNextAt,
                PriorRefreshAt = priorRefreshAt,
                PriorExhausted = priorExhausted
            };
            return true;
        }

        /// <summary>Finish one reservation and optionally charge its authorized send.</summary>
        public bool CompleteAttempt(AttemptReservation reservation,
            float nowSeconds, bool authorized)
        {
            if (reservation == null || !ReferenceEquals(reservation.Owner, this) ||
                reservation.Completed)
                return false;
            reservation.Completed = true;
            Episode episode = reservation.Episode as Episode;
            if (episode == null) return false;
            episode.InFlight = false;
            if (!entries.TryGetValue(reservation.ActorSteamId,
                    out Episode current) || !ReferenceEquals(current, episode))
                return false;
            if (!authorized || !MarkAttempt(reservation.ActorSteamId, nowSeconds))
            {
                episode.Attempts = reservation.PriorAttempts;
                episode.Episodes = reservation.PriorEpisodes;
                episode.NextAt = reservation.PriorNextAt;
                episode.RefreshAt = reservation.PriorRefreshAt;
                episode.Exhausted = reservation.PriorExhausted;
                return !authorized;
            }
            return true;
        }

        /// <summary>
        /// Record one delivery attempt and advance the schedule, whether or not the
        /// transport accepted it. A failed send must consume the attempt, otherwise
        /// a stalled transport would retry every frame instead of at the reviewed
        /// cadence.
        /// </summary>
        public bool MarkAttempt(ulong actorSteamId, float nowSeconds)
        {
            if (actorSteamId == 0UL ||
                !BaselineConvergencePolicy.IsFiniteSeconds(nowSeconds) ||
                nowSeconds < 0f ||
                !entries.TryGetValue(actorSteamId, out Episode episode) ||
                episode.Exhausted || episode.InFlight)
                return false;
            if (episode.Attempts >= PartyConvergencePolicy.MaxHeadNotices)
            {
                if (episode.Episodes + 1 >=
                    PartyConvergencePolicy.BaselineRefreshEpisodes)
                {
                    episode.Exhausted = true;
                    return false;
                }
                episode.Episodes++;
                episode.Attempts = 0;
                episode.NextAt = nowSeconds;
            }
            episode.Attempts++;
            episode.NextAt = nowSeconds +
                PartyConvergencePolicy.HeadNoticeRetrySeconds;
            if (episode.Attempts >= PartyConvergencePolicy.MaxHeadNotices)
                episode.RefreshAt = nowSeconds +
                    PartyConvergencePolicy.BaselineRefreshSeconds;
            return true;
        }

        /// <summary>Alias for a delivered attempt, kept for call-site clarity.</summary>
        public bool MarkSent(ulong actorSteamId, float nowSeconds) =>
            MarkAttempt(actorSteamId, nowSeconds);

        /// <summary>Whether this member spent every refresh episode.</summary>
        public bool IsExhausted(ulong actorSteamId) =>
            entries.TryGetValue(actorSteamId, out Episode episode) &&
            episode.Exhausted;

        /// <summary>Whether this member has a delivery schedule.</summary>
        public bool IsTracked(ulong actorSteamId) =>
            entries.ContainsKey(actorSteamId);

        /// <summary>The members whose schedule is exhausted, ascending.</summary>
        public ulong[] CopyExhaustedActors()
        {
            var actors = new List<ulong>();
            foreach (KeyValuePair<ulong, Episode> entry in entries)
                if (entry.Value.Exhausted) actors.Add(entry.Key);
            actors.Sort();
            return actors.ToArray();
        }

        /// <summary>
        /// Give one re-enrolled member a fresh schedule. Called when that exact
        /// actor gets a new authenticated readiness request; it never resets other
        /// members and never changes a confirmed member.
        /// </summary>
        public bool Reset(ulong actorSteamId)
        {
            if (actorSteamId == 0UL) return false;
            return entries.Remove(actorSteamId);
        }

        /// <summary>Forget every schedule, for a new transaction or session.</summary>
        public void ResetAll()
        {
            entries.Clear();
        }
    }
}
