namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The three bounded waits of one world-entry load attempt.
    ///
    /// A load attempt is a sequence of waits: every expected peer has to report
    /// ready, then prepare its local keeper, and finally the host releases. Only the
    /// last of those (the post-load warmup) used to be bounded, so a peer that stayed
    /// in the lobby but stopped answering left every other peer waiting forever with
    /// no way out but leaving the lobby. Each wait now ends that peer's own attempt
    /// with a reason and returns it to the menu, which is what the roadmap requires:
    /// a required-player timeout aborts the load cycle or restarts it with a new
    /// frozen roster, and must never silently shrink the roster or fail open into
    /// simulation.
    ///
    /// The budgets are ordered by what they cover, not by taste:
    ///
    /// <list type="bullet">
    /// <item><c>ReadySeconds</c> covers another peer's native load, which includes
    /// reading a transferred save from disk, so it is the longest wait and never
    /// shorter than the post-load warmup budget.</item>
    /// <item><c>ReleaseSeconds</c> covers the other peers' post-load setup, which
    /// each of them already bounds by its own warmup budget. It therefore only needs
    /// a margin above that budget: a peer whose setup fails reports its own failure
    /// first, and this budget is the backstop for a peer that stops answering
    /// silently.</item>
    /// <item><c>PostLoadWarmupSeconds</c> is the existing per-peer setup
    /// observation, unchanged.</item>
    /// </list>
    ///
    /// These are receive-side local deadlines on caller-supplied real time, so a
    /// paused or time-scale-zero game cannot stop them from expiring.
    /// </summary>
    public static class WorldEntryWaitBudget
    {
        /// <summary>Waiting for every expected peer's readiness answer.</summary>
        public const float ReadySeconds = 60f;

        /// <summary>Waiting for the host's release after preparation began.</summary>
        public const float ReleaseSeconds = 45f;

        /// <summary>The existing per-peer post-load setup observation.</summary>
        public const float PostLoadWarmupSeconds = 30f;
    }
}
