using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum WorldEntryWarmupStatus
    {
        Pending,
        Ready,
        Failed,
        Cancelled
    }

    /// <summary>
    /// A bounded readiness observation, not a world-entry authorization. The
    /// caller must bind it to one load cycle and validate that cycle at release.
    /// </summary>
    internal sealed class WorldEntryWarmupTimer
    {
        private readonly double startedAt;
        private readonly double timeout;
        private readonly double settle;
        private double lastPolledAt;
        private double readySince;
        private bool hasReadyObservation;

        public WorldEntryWarmupTimer(double startedAt, double timeout, double settle)
        {
            if (!IsFinite(startedAt) || startedAt < 0.0)
                throw new ArgumentOutOfRangeException(nameof(startedAt));
            if (!IsFinite(timeout) || timeout <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(timeout));
            if (!IsFinite(settle) || settle < 0.0 || settle > timeout)
                throw new ArgumentOutOfRangeException(nameof(settle));

            this.startedAt = startedAt;
            this.timeout = timeout;
            this.settle = settle;
            lastPolledAt = startedAt;
            Status = WorldEntryWarmupStatus.Pending;
        }

        public WorldEntryWarmupStatus Status { get; private set; }

        public WorldEntryWarmupStatus Poll(double now, bool ready)
        {
            if (Status != WorldEntryWarmupStatus.Pending)
                return Status;
            if (!IsFinite(now) || now < lastPolledAt)
                return Status = WorldEntryWarmupStatus.Failed;

            lastPolledAt = now;
            double elapsed = now - startedAt;
            if (elapsed > timeout)
                return Status = WorldEntryWarmupStatus.Failed;

            if (!ready)
            {
                hasReadyObservation = false;
            }
            else
            {
                if (!hasReadyObservation)
                {
                    readySince = now;
                    hasReadyObservation = true;
                }

                if (now - readySince >= settle)
                    return Status = WorldEntryWarmupStatus.Ready;
            }

            if (elapsed >= timeout)
                Status = WorldEntryWarmupStatus.Failed;
            return Status;
        }

        public void Cancel()
        {
            // A completed observation still belongs to its original load. A
            // reset can revoke it, but cannot turn a failed load into a new one.
            if (Status != WorldEntryWarmupStatus.Failed)
                Status = WorldEntryWarmupStatus.Cancelled;
        }

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }
    }
}
