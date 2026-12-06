using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Native work-item boundary, owned by one thread. IsCurrent must validate
    /// the exact world and ticket; it is not just a non-null check.
    /// Each enqueue must either return after accepting the exact update or throw
    /// before acceptance. Adapters must inspect native queue identity after an
    /// ambiguous native exception instead of reporting an accepted update as
    /// refused. Queue/completion scheduling must likewise tolerate stage retries.
    /// ScheduleCompletion invokes its callback only after this batch's native
    /// graph work completes; queue admission alone is not completion.
    /// </summary>
    internal interface INavigationRescanBatchBoundary
    {
        bool IsCurrent { get; }
        void EnqueueUpdate(NavigationRescanTile tile, int floodGraph, bool requiresFloodFill);
        void QueueGraphUpdates();
        void ScheduleCompletion(Action completed);
    }

    /// <summary>
    /// Prepares at most two tiles inside the native Astar work-item gate. The
    /// unfinished preparation remains ahead of graph work while a stage fails,
    /// so a retry cannot let partially prepared graph pairs run out of order.
    /// Prepare(true) deliberately remains false on failure: forcing must not
    /// turn an incomplete native operation into a successful rescan.
    /// This runner does not sleep, busy-retry, claim native transactionality,
    /// commit the dirty queue, or cancel old-world native work.
    /// </summary>
    internal sealed class NavigationRescanBatchRunner
    {
        private readonly NavigationRescanBatch batch;
        private readonly INavigationRescanBatchBoundary boundary;
        private readonly Action<bool> finish;
        private readonly Action completionCallback;
        private int nextUpdate;
        private bool updatesQueued;
        private bool completionScheduled;
        private bool preparing;
        private bool completing;
        private bool finished;

        internal NavigationRescanBatchRunner(NavigationRescanBatch batch,
            INavigationRescanBatchBoundary boundary, Action<bool> finish)
        {
            if (batch == null) throw new ArgumentNullException(nameof(batch));
            if (batch.Count < 1 || batch.Count > 2)
                throw new ArgumentOutOfRangeException(nameof(batch), "A rescan batch must contain one or two tiles.");
            this.batch = batch;
            this.boundary = boundary ?? throw new ArgumentNullException(nameof(boundary));
            this.finish = finish ?? throw new ArgumentNullException(nameof(finish));
            completionCallback = OnCompleted;
        }

        /// <summary>
        /// True releases this preparation work item; it does not certify graph
        /// completion. False retains it for a later native retry, even if forced.
        /// A bounded caller owns retry cadence and diagnostics for stalled work.
        /// </summary>
        internal bool Prepare(bool force)
        {
            if (finished) return true;
            if (preparing) return false;
            preparing = true;
            try
            {
                if (FinishIfObsolete()) return true;
                if (completionScheduled) return true;
                while (nextUpdate < batch.Count * 2)
                {
                    if (FinishIfObsolete()) return true;
                    int tileIndex = nextUpdate / 2;
                    boundary.EnqueueUpdate(batch[tileIndex],
                        nextUpdate % 2 == 0 ? 0 : 2,
                        tileIndex == batch.Count - 1);
                    // Never advance over an update whose acceptance is unknown.
                    nextUpdate++;
                    if (FinishIfObsolete()) return true;
                }

                if (!updatesQueued)
                {
                    if (FinishIfObsolete()) return true;
                    boundary.QueueGraphUpdates();
                    updatesQueued = true;
                    if (FinishIfObsolete()) return true;
                }
                if (!completionScheduled)
                {
                    if (FinishIfObsolete()) return true;
                    boundary.ScheduleCompletion(completionCallback);
                    completionScheduled = true;
                    if (FinishIfObsolete()) return true;
                }
                return true;
            }
            catch (Exception)
            {
                // Accepted prefix/stages remain owned by this runner. Do not
                // claim completion or spin here; the next call resumes its tail.
                // A synchronous completion callback may already have finished.
                return finished;
            }
            finally { preparing = false; }
        }

        private bool FinishIfObsolete()
        {
            if (finished) return true;
            if (!boundary.IsCurrent)
            {
                Finish(false);
                return true;
            }
            return finished;
        }

        private void OnCompleted()
        {
            if (finished || completing) return;
            completing = true;
            try
            {
                bool current;
                try { current = boundary.IsCurrent; }
                catch (Exception) { current = false; }
                Finish(current);
            }
            finally { completing = false; }
        }

        private void Finish(bool completed)
        {
            if (finished) return;
            // Retire before external callbacks: a duplicate marker, reentrant
            // Prepare or completion-created successor cannot finish this twice.
            finished = true;
            finish(completed);
        }
    }
}
