using System;

namespace GraveyardKeeperCoop.Utils
{
    /// <summary>Bounded diagnostic counters; never consulted for gameplay decisions.</summary>
    internal sealed class CallbackTimingWindow
    {
        private bool started;
        private double windowStartedAt;
        private int count;
        private double totalMilliseconds;
        private double maximumMilliseconds;

        internal struct Summary
        {
            public int Count;
            public double Seconds;
            public double TotalMilliseconds;
            public double MaximumMilliseconds;
        }

        public bool Record(double now, double milliseconds, out Summary summary)
        {
            summary = default(Summary);
            if (double.IsNaN(now) || double.IsInfinity(now) ||
                double.IsNaN(milliseconds) || double.IsInfinity(milliseconds) || milliseconds < 0)
                return false;
            if (!started || now < windowStartedAt)
            {
                Reset();
                started = true;
                windowStartedAt = now;
            }
            count++;
            totalMilliseconds += milliseconds;
            maximumMilliseconds = Math.Max(maximumMilliseconds, milliseconds);
            if (now - windowStartedAt < 5d)
                return false;

            summary = new Summary
            {
                Count = count,
                Seconds = now - windowStartedAt,
                TotalMilliseconds = totalMilliseconds,
                MaximumMilliseconds = maximumMilliseconds
            };
            Reset();
            return true;
        }

        public void Reset()
        {
            started = false;
            count = 0;
            totalMilliseconds = 0;
            maximumMilliseconds = 0;
        }
    }
}
