using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// Per-actor command budget for the host command dispatcher. It bounds how
    /// much receipt-gate work one admitted player can ask the host to do in a
    /// second, so a client that loops on a command cannot fill the gate's
    /// non-evicting receipt table or starve the other players' commands.
    ///
    /// The budget is a fixed window: at most a set number of commands per
    /// actor per window, counted from that actor's first command in it.
    ///
    /// <list type="bullet">
    /// <item>Bounded by the session size. At most as many actors are tracked
    /// as a lobby can hold; a further actor is refused instead of stored, so
    /// the table cannot grow from what peers send. The dispatcher only asks
    /// for an actor it has already found admitted, so in a healthy session the
    /// table never fills.</item>
    /// <item>Self-healing without being more generous. When the table is full,
    /// entries whose window has run out are dropped first. Such an entry holds
    /// no remaining restriction (its actor would get a new window anyway), so
    /// dropping it cannot hand anyone an extra burst, and a departed player
    /// the host forgot to release cannot lock a later one out for good.</item>
    /// <item>Time is the caller's. Nothing here reads a clock. A reading
    /// earlier than the window's start counts as no time passed, so a clock
    /// fault can make the limiter stricter but never looser. The price is
    /// that every reading must come from one monotonic source: a single
    /// reading far ahead of real time starts a window that no earlier
    /// reading ends, so that actor stays at its budget until
    /// <see cref="Forget"/> or <see cref="Clear"/> removes the entry.</item>
    /// </list>
    ///
    /// Not synchronized: it belongs to the one thread that dispatches host
    /// commands.
    /// </summary>
    public sealed class HostCommandRateLimiter
    {
        public const int DefaultMaximumCommandsPerWindow = 64;

        /// <summary>One second, in the 100-nanosecond ticks callers pass.</summary>
        public const long DefaultWindowTicks = 10000000L;

        /// <summary>
        /// Deliberately the frozen lobby roster's own bound rather than a
        /// second number, so the two cannot drift apart.
        /// </summary>
        public const int MaximumActors =
            FrozenLobbyAdmissionRoster.MaximumMembers;

        private sealed class Window
        {
            public long StartTicks;
            public int Count;
        }

        private readonly Dictionary<ulong, Window> windows =
            new Dictionary<ulong, Window>();
        private readonly int maximumCommandsPerWindow;
        private readonly long windowTicks;

        public HostCommandRateLimiter()
            : this(DefaultMaximumCommandsPerWindow, DefaultWindowTicks)
        {
        }

        public HostCommandRateLimiter(
            int maximumCommandsPerWindow,
            long windowTicks)
        {
            if (maximumCommandsPerWindow <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maximumCommandsPerWindow));
            }
            if (windowTicks <= 0L)
                throw new ArgumentOutOfRangeException(nameof(windowTicks));

            this.maximumCommandsPerWindow = maximumCommandsPerWindow;
            this.windowTicks = windowTicks;
        }

        public int MaximumCommandsPerWindow => maximumCommandsPerWindow;
        public long WindowTicks => windowTicks;
        public int TrackedActorCount => windows.Count;

        /// <summary>
        /// Count one command for the actor and say whether it is within the
        /// budget. A refused command is not counted, so a sender that keeps
        /// hammering after the limit does not push its own window forward and
        /// is admitted again as soon as the window ends.
        /// </summary>
        public bool TryAdmit(ulong actorSteamId, long nowTicks)
        {
            if (actorSteamId == 0UL)
                return false;

            if (!windows.TryGetValue(actorSteamId, out Window window))
            {
                if (windows.Count >= MaximumActors)
                    RemoveExpired(nowTicks);
                if (windows.Count >= MaximumActors)
                    return false;

                windows.Add(
                    actorSteamId,
                    new Window { StartTicks = nowTicks, Count = 1 });
                return true;
            }

            if (HasExpired(window, nowTicks))
            {
                window.StartTicks = nowTicks;
                window.Count = 1;
                return true;
            }
            if (window.Count >= maximumCommandsPerWindow)
                return false;

            window.Count++;
            return true;
        }

        /// <summary>
        /// Release one actor's slot when that player leaves, so the next
        /// player to join is not competing with a departed one for room.
        /// </summary>
        public void Forget(ulong actorSteamId)
        {
            windows.Remove(actorSteamId);
        }

        /// <summary>
        /// Drop every window. A new application session has a new roster, and
        /// a budget spent in the previous one says nothing about it.
        /// </summary>
        public void Clear()
        {
            windows.Clear();
        }

        private bool HasExpired(Window window, long nowTicks)
        {
            if (nowTicks < window.StartTicks)
                return false;

            // The subtraction is done unsigned so two readings at opposite
            // ends of the signed range cannot wrap into a small elapsed time.
            ulong elapsed = unchecked((ulong)nowTicks - (ulong)window.StartTicks);
            return elapsed >= (ulong)windowTicks;
        }

        private void RemoveExpired(long nowTicks)
        {
            List<ulong> expired = null;
            foreach (KeyValuePair<ulong, Window> pair in windows)
            {
                if (!HasExpired(pair.Value, nowTicks))
                    continue;
                if (expired == null)
                    expired = new List<ulong>();
                expired.Add(pair.Key);
            }

            if (expired == null)
                return;
            for (int index = 0; index < expired.Count; index++)
                windows.Remove(expired[index]);
        }
    }
}
