using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Whether a host-executed interaction may go ahead on the grounds of how
    /// often its player asks and where that player stands. Zero is the refused
    /// value; only <see cref="Admit"/> is a yes.
    /// </summary>
    internal enum InteractionAdmissionDecision : byte
    {
        None = 0,
        Admit = 1,
        NonFinite = 2,
        OutOfRange = 3,
        WrongZone = 4,
        RateLimited = 5,
        Unlocated = 6
    }

    /// <summary>
    /// What the host knows about where the acting player and the target are.
    /// The values are the host's own view of both; nothing here is read from
    /// the request.
    /// </summary>
    internal struct InteractionAdmissionFacts
    {
        public InteractionAdmissionFacts(
            bool located,
            float actorX,
            float actorY,
            float targetX,
            float targetY,
            float maximumRange,
            bool sameZone)
        {
            Located = located;
            ActorX = actorX;
            ActorY = actorY;
            TargetX = targetX;
            TargetY = targetY;
            MaximumRange = maximumRange;
            SameZone = sameZone;
        }

        /// <summary>
        /// False when the host could not place the player's avatar or the
        /// target. The default value is therefore unlocated, not "at the
        /// origin, in range".
        /// </summary>
        public bool Located { get; }

        public float ActorX { get; }
        public float ActorY { get; }
        public float TargetX { get; }
        public float TargetY { get; }

        /// <summary>Largest allowed distance, inclusive, in world units.</summary>
        public float MaximumRange { get; }

        public bool SameZone { get; }
    }

    /// <summary>
    /// A per-player sliding window over admitted operations: at most a set
    /// number in any span of the window's length. A sliding window is used
    /// instead of a fixed one so a burst cannot straddle a window boundary and
    /// get twice the budget.
    ///
    /// <list type="bullet">
    /// <item>Bounded. A fixed number of players is tracked and each holds a
    /// fixed number of timestamps. A further player is refused, not stored, so
    /// the table cannot grow from what peers send.</item>
    /// <item>Self-healing without being more generous. When the table is full,
    /// entries with nothing left inside the window are dropped first. Such an
    /// entry restricts nobody, so dropping it hands out no extra budget, and a
    /// departed player cannot lock a later one out for good.</item>
    /// <item>A refusal is not counted, so a sender that keeps asking does not
    /// push its own window forward.</item>
    /// <item>Time is the caller's. Nothing here reads a clock. A reading
    /// earlier than the player's latest one counts as no time passed, so a
    /// clock fault can make the window stricter but never looser. Every
    /// reading must come from one monotonic source: a single reading far ahead
    /// of real time keeps that player at its budget until
    /// <see cref="Forget"/> or <see cref="Clear"/> removes the entry.</item>
    /// </list>
    ///
    /// Not synchronized: its owner serializes access.
    /// </summary>
    internal sealed class InteractionRateWindow
    {
        /// <summary>
        /// Generous on purpose. A legitimate player sends one terminal per
        /// object it finishes; the budget is there to bound host work, not to
        /// pace play.
        /// </summary>
        public const int DefaultMaximumOperationsPerWindow = 8;

        public const long DefaultWindowMilliseconds = 1000L;

        /// <summary>Upper bound on the per-player timestamp ring.</summary>
        public const int MaximumOperationsPerWindowLimit = 64;

        /// <summary>
        /// Room for more players than a lobby admits, so a healthy session
        /// never fills the table.
        /// </summary>
        public const int MaximumActors = 8;

        private sealed class Entry
        {
            public long[] Times;
            public int Start;
            public int Count;
            public long Latest;
        }

        private readonly Dictionary<ulong, Entry> entries =
            new Dictionary<ulong, Entry>();
        private readonly int maximumOperationsPerWindow;
        private readonly long windowMilliseconds;

        public InteractionRateWindow()
            : this(
                DefaultMaximumOperationsPerWindow,
                DefaultWindowMilliseconds)
        {
        }

        public InteractionRateWindow(
            int maximumOperationsPerWindow,
            long windowMilliseconds)
        {
            if (maximumOperationsPerWindow <= 0 ||
                maximumOperationsPerWindow > MaximumOperationsPerWindowLimit)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maximumOperationsPerWindow));
            }
            if (windowMilliseconds <= 0L)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(windowMilliseconds));
            }

            this.maximumOperationsPerWindow = maximumOperationsPerWindow;
            this.windowMilliseconds = windowMilliseconds;
        }

        public int MaximumOperationsPerWindow => maximumOperationsPerWindow;
        public long WindowMilliseconds => windowMilliseconds;
        public int TrackedActorCount => entries.Count;

        /// <summary>
        /// Count one operation for the player and say whether it is within the
        /// budget. The null player is never admitted and never stored.
        /// </summary>
        public bool TryAdmit(ulong actorSteamId, long nowMilliseconds)
        {
            if (actorSteamId == 0UL)
                return false;

            if (!entries.TryGetValue(actorSteamId, out Entry entry))
            {
                if (entries.Count >= MaximumActors)
                    RemoveIdle(nowMilliseconds);
                if (entries.Count >= MaximumActors)
                    return false;

                entry = new Entry
                {
                    Times = new long[maximumOperationsPerWindow],
                    Latest = nowMilliseconds
                };
                entries.Add(actorSteamId, entry);
            }

            // A reading behind the latest one is treated as the latest one:
            // time never runs backwards for a player's window.
            long effectiveNow = nowMilliseconds < entry.Latest
                ? entry.Latest
                : nowMilliseconds;
            entry.Latest = effectiveNow;
            DropExpired(entry, effectiveNow);
            if (entry.Count >= maximumOperationsPerWindow)
                return false;

            int slot = (entry.Start + entry.Count) % entry.Times.Length;
            entry.Times[slot] = effectiveNow;
            entry.Count++;
            return true;
        }

        /// <summary>Release one player's entry when that player leaves.</summary>
        public void Forget(ulong actorSteamId)
        {
            entries.Remove(actorSteamId);
        }

        /// <summary>
        /// Drop every entry. A new session has a new roster, and a budget
        /// spent in the previous one says nothing about it.
        /// </summary>
        public void Clear()
        {
            entries.Clear();
        }

        private bool HasExpired(long time, long nowMilliseconds)
        {
            if (nowMilliseconds < time)
                return false;

            // Unsigned so two readings at opposite ends of the signed range
            // cannot wrap into a small elapsed time.
            ulong elapsed = unchecked((ulong)nowMilliseconds - (ulong)time);
            return elapsed >= (ulong)windowMilliseconds;
        }

        private void DropExpired(Entry entry, long nowMilliseconds)
        {
            while (entry.Count > 0 &&
                   HasExpired(entry.Times[entry.Start], nowMilliseconds))
            {
                entry.Start = (entry.Start + 1) % entry.Times.Length;
                entry.Count--;
            }
        }

        private void RemoveIdle(long nowMilliseconds)
        {
            List<ulong> idle = null;
            foreach (KeyValuePair<ulong, Entry> pair in entries)
            {
                Entry entry = pair.Value;

                // Timestamps are stored in order, so the newest one decides
                // whether anything is still inside the window.
                if (entry.Count > 0)
                {
                    int newest =
                        (entry.Start + entry.Count - 1) % entry.Times.Length;
                    if (!HasExpired(entry.Times[newest], nowMilliseconds))
                        continue;
                }

                if (idle == null)
                    idle = new List<ulong>();
                idle.Add(pair.Key);
            }

            if (idle == null)
                return;
            for (int index = 0; index < idle.Count; index++)
                entries.Remove(idle[index]);
        }
    }

    /// <summary>
    /// The checks a host-executed interaction passes after its request, sender,
    /// session and ledger position have been validated and before anything is
    /// mutated: is this player asking too often, and is the player's avatar
    /// plausibly at the target.
    ///
    /// The two halves are separate because they are asked at different points.
    /// The rate question comes before the target is looked up, since the lookup
    /// is the work the budget bounds. The reach question needs the target.
    ///
    /// Not every refusal is enforced yet, and the table in
    /// <see cref="IsEnforced"/> says which. The rate budget and a non-finite
    /// coordinate are refused outright. Range, zone and an avatar the host
    /// cannot place are reported but let through: the host only sees a remote
    /// avatar's replicated position, which trails the player, and the distance
    /// at which legitimate work happens has not been measured in a live
    /// session. A bound that is too tight would break the prologue, so those
    /// three stay observations until they are calibrated.
    ///
    /// There is deliberately no hit-point rule here. Whether the target has
    /// really reached zero on the host is a separate, open question.
    /// </summary>
    internal static class InteractionAdmissionPolicy
    {
        /// <summary>
        /// Ten tiles of ninety-six world units. Uncalibrated: it is the bound
        /// the observation is reported against, not a measured reach.
        /// </summary>
        public const float DefaultMaximumRange = 960f;

        /// <summary>
        /// Count the request against the player's budget. A missing window is
        /// a refusal: no budget means no admission, not an unlimited one.
        /// </summary>
        public static InteractionAdmissionDecision EvaluateRate(
            InteractionRateWindow window,
            ulong actorSteamId,
            long nowMilliseconds)
        {
            if (window == null ||
                !window.TryAdmit(actorSteamId, nowMilliseconds))
            {
                return InteractionAdmissionDecision.RateLimited;
            }

            return InteractionAdmissionDecision.Admit;
        }

        /// <summary>
        /// Compare the host's view of the player's avatar with the target.
        /// The order is fixed: unusable numbers first, because nothing can be
        /// concluded from them; then the zone, the coarser fact; then the
        /// distance, inclusive of the bound.
        /// </summary>
        public static InteractionAdmissionDecision EvaluateReach(
            InteractionAdmissionFacts facts)
        {
            if (!facts.Located)
                return InteractionAdmissionDecision.Unlocated;

            if (!IsFinite(facts.ActorX) || !IsFinite(facts.ActorY) ||
                !IsFinite(facts.TargetX) || !IsFinite(facts.TargetY) ||
                !IsFinite(facts.MaximumRange) || facts.MaximumRange < 0f)
            {
                return InteractionAdmissionDecision.NonFinite;
            }

            if (!facts.SameZone)
                return InteractionAdmissionDecision.WrongZone;

            // Widened before squaring so two far-apart finite positions
            // cannot overflow into infinity and compare as out of range by
            // accident, or as in range against an infinite square.
            double deltaX = (double)facts.ActorX - facts.TargetX;
            double deltaY = (double)facts.ActorY - facts.TargetY;
            double range = facts.MaximumRange;
            if ((deltaX * deltaX) + (deltaY * deltaY) > range * range)
                return InteractionAdmissionDecision.OutOfRange;

            return InteractionAdmissionDecision.Admit;
        }

        /// <summary>
        /// Both halves in the order the host takes them: the budget first, so
        /// a request that is refused for where its player stands has still
        /// been counted.
        /// </summary>
        public static InteractionAdmissionDecision Evaluate(
            InteractionAdmissionFacts facts,
            InteractionRateWindow window,
            ulong actorSteamId,
            long nowMilliseconds)
        {
            InteractionAdmissionDecision rate = EvaluateRate(
                window,
                actorSteamId,
                nowMilliseconds);
            return rate == InteractionAdmissionDecision.Admit
                ? EvaluateReach(facts)
                : rate;
        }

        /// <summary>
        /// Whether a decision stops the operation. Every value is listed; an
        /// unknown value, and the refused default, stop it.
        /// </summary>
        public static bool IsEnforced(InteractionAdmissionDecision decision)
        {
            switch (decision)
            {
                case InteractionAdmissionDecision.Admit:
                    return false;
                case InteractionAdmissionDecision.RateLimited:
                case InteractionAdmissionDecision.NonFinite:
                    return true;

                // Observed only until a live session calibrates them.
                case InteractionAdmissionDecision.OutOfRange:
                case InteractionAdmissionDecision.WrongZone:
                case InteractionAdmissionDecision.Unlocated:
                    return false;

                default:
                    return true;
            }
        }

        /// <summary>
        /// The fixed diagnostic code for a decision. Codes are constants so a
        /// log line never carries a position or anything a peer chose.
        /// </summary>
        public static string GetDiagnosticCode(
            InteractionAdmissionDecision decision)
        {
            switch (decision)
            {
                case InteractionAdmissionDecision.Admit:
                    return "admission_admit";
                case InteractionAdmissionDecision.NonFinite:
                    return "admission_non_finite";
                case InteractionAdmissionDecision.OutOfRange:
                    return "admission_range";
                case InteractionAdmissionDecision.WrongZone:
                    return "admission_zone";
                case InteractionAdmissionDecision.RateLimited:
                    return "admission_rate";
                case InteractionAdmissionDecision.Unlocated:
                    return "admission_unlocated";
                default:
                    return "admission_rejected";
            }
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }
    }
}
