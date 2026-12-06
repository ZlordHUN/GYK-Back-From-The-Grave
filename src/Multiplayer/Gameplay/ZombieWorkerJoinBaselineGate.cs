using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Keeps a join baseline from undoing a newer worker notice. The receiver calls this at the notice and baseline
    /// queue boundaries; the worker ids are bounded by the registry row limit and reset on each session epoch.
    /// </summary>
    internal sealed class ZombieWorkerJoinBaselineGate
    {
        private readonly int maximumWorkers;
        private readonly HashSet<long> liveUpdatedWorkers = new HashSet<long>();
        private bool hasEpoch;
        private ulong epoch;

        internal ZombieWorkerJoinBaselineGate(int maximumWorkers)
        {
            if (maximumWorkers < 1) throw new ArgumentOutOfRangeException(nameof(maximumWorkers));
            this.maximumWorkers = maximumWorkers;
        }

        internal int TrackedWorkerCount => liveUpdatedWorkers.Count;

        /// <summary>Begins a new session epoch and clears supersession state. True when the epoch changed.</summary>
        internal bool ObserveEpoch(ulong nextEpoch)
        {
            if (hasEpoch && epoch == nextEpoch) return false;
            hasEpoch = true;
            epoch = nextEpoch;
            liveUpdatedWorkers.Clear();
            return true;
        }

        /// <summary>
        /// Records a live notice and removes any older deferred baseline for that worker and epoch. A waiting live notice
        /// remains the source of truth until it resolves; a later baseline is suppressed even if it arrives first.
        /// </summary>
        internal void ObserveLiveUpdate<T>(ulong noticeEpoch, long worker,
            IList<T> waitingBaselines, Func<T, long> workerId, Func<T, ulong> entryEpoch,
            Func<long, bool> isRegistered)
        {
            ObserveEpoch(noticeEpoch);
            if (waitingBaselines != null && workerId != null && entryEpoch != null)
            {
                for (int i = waitingBaselines.Count - 1; i >= 0; i--)
                {
                    T entry = waitingBaselines[i];
                    if (entry != null && workerId(entry) == worker && entryEpoch(entry) == noticeEpoch)
                        waitingBaselines.RemoveAt(i);
                }
            }

            if (liveUpdatedWorkers.Contains(worker)) return;
            if (liveUpdatedWorkers.Count >= maximumWorkers && isRegistered != null)
                liveUpdatedWorkers.RemoveWhere(id => !isRegistered(id));
            if (liveUpdatedWorkers.Count < maximumWorkers)
                liveUpdatedWorkers.Add(worker);
        }

        /// <summary>True when the baseline row may be queued for later application.</summary>
        internal bool MayQueueBaseline(ulong baselineEpoch, long worker, bool hasWaitingLiveNotice)
        {
            ObserveEpoch(baselineEpoch);
            return !hasWaitingLiveNotice && !liveUpdatedWorkers.Contains(worker);
        }

        /// <summary>The receiver has consumed the complete join baseline for this epoch.</summary>
        internal void CompleteBaseline(ulong baselineEpoch)
        {
            ObserveEpoch(baselineEpoch);
            liveUpdatedWorkers.Clear();
        }
    }
}
