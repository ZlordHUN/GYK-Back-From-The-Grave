using System;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// One-way process admission between the startup checkpoint cleanup and the
    /// first campaign load (or the host checkpoint coordinator's first binding).
    /// <para>
    /// The startup cleanup enters this admission before it reads the checkpoint
    /// catalog. A native campaign load, a new campaign, or the coordinator's
    /// first binding marks the load side: a cleanup that has not begun is refused
    /// and a cleanup already running stops before its next deletion. The load
    /// side waits a bounded time for the cleanup to leave and is refused if it
    /// cannot, so a load never begins under an applying cleanup. The load side is
    /// one-way for the process: once a campaign can have touched the catalog,
    /// automatic startup cleanup never starts again. That is intentional; the
    /// next process start retries any deferred cleanup.
    /// </para>
    /// <para>
    /// Filesystem leases and publication journals still protect individual
    /// files. This gate supplies the missing lifecycle ordering: cleanup cannot
    /// straddle a new load, and a refused load leaves all cleanup evidence in
    /// place for the next run. It carries no campaign, actor or save authority.
    /// </para>
    /// </summary>
    internal static class CheckpointLoadAdmission
    {
        /// <summary>
        /// How long a load waits for an applying startup cleanup to stop before
        /// the load is refused. A cleanup checks the load side before every
        /// deletion, so the wait is normally one bounded filesystem step.
        /// </summary>
        internal const int DefaultWaitMilliseconds = 5000;

        private static readonly object Sync = new object();
        private static bool loadStarted;
        private static bool cleanupActive;
        private static object cleanupOwner;

        /// <summary>True once this process admitted a load or a coordinator binding.</summary>
        internal static bool IsLoadStarted
        {
            get { lock (Sync) return loadStarted; }
        }

        /// <summary>True while a startup cleanup owns the admission.</summary>
        internal static bool HasActiveCleanup
        {
            get { lock (Sync) return cleanupActive; }
        }

        /// <summary>
        /// Marks the process's load side. Returns false only when a startup
        /// cleanup is still applying after <see cref="DefaultWaitMilliseconds"/>;
        /// the caller must then refuse the load. A later call succeeds once the
        /// cleanup has left. The load side stays marked even after a refusal: a
        /// startup cleanup must not begin after a load was attempted.
        /// </summary>
        internal static bool TryBeginLoad(out string refusal)
            => TryBeginLoad(DefaultWaitMilliseconds, out refusal);

        internal static bool TryBeginLoad(int waitMilliseconds, out string refusal)
        {
            refusal = null;
            if (waitMilliseconds < 0) waitMilliseconds = 0;
            lock (Sync)
            {
                // Set the one-way side before waiting: a cleanup checks it
                // between deletions and leaves at its next check.
                loadStarted = true;
                if (!cleanupActive) return true;

                int deadline = Environment.TickCount + waitMilliseconds;
                while (cleanupActive)
                {
                    int remaining = deadline - Environment.TickCount;
                    if (remaining <= 0)
                    {
                        refusal = "checkpoint cleanup is still running";
                        return false;
                    }
                    Monitor.Wait(Sync, remaining);
                }
                return true;
            }
        }

        /// <summary>
        /// Enters the startup-cleanup side. Returns a token, or null when a load
        /// has started or another cleanup already owns it. The caller must give
        /// the token back through <see cref="EndCleanup"/>.
        /// </summary>
        internal static object TryBeginCleanup()
        {
            lock (Sync)
            {
                if (loadStarted || cleanupActive) return null;
                var owner = new object();
                cleanupOwner = owner;
                cleanupActive = true;
                return owner;
            }
        }

        /// <summary>True while this exact cleanup may still mutate the catalog.</summary>
        internal static bool IsCurrent(object owner)
        {
            lock (Sync)
                return owner != null && cleanupActive &&
                    ReferenceEquals(cleanupOwner, owner) && !loadStarted;
        }

        /// <summary>Leaves the startup-cleanup side and wakes a waiting load.</summary>
        internal static void EndCleanup(object owner)
        {
            if (owner == null) return;
            lock (Sync)
            {
                if (!ReferenceEquals(cleanupOwner, owner)) return;
                cleanupOwner = null;
                cleanupActive = false;
                Monitor.PulseAll(Sync);
            }
        }

        /// <summary>Clears the process-wide state for one test; never called in production.</summary>
        internal static void ResetForTests()
        {
            lock (Sync)
            {
                loadStarted = false;
                cleanupActive = false;
                cleanupOwner = null;
                Monitor.PulseAll(Sync);
            }
        }
    }
}
