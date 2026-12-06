using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Bounded per-opcode, per-sender log throttle for dropped or faulting
    /// receive packets. A malformed-packet flood must not be able to grow the
    /// throttle's own memory or turn every frame into a log write, so the entry
    /// table is capped and the oldest expiry is evicted instead of growing.
    /// </summary>
    public sealed class ReceiveFaultThrottle
    {
        public const int DefaultMaxEntries = 64;
        public const float DefaultIntervalSeconds = 30f;

        private readonly struct FaultKey : IEquatable<FaultKey>
        {
            public FaultKey(ulong senderSteamId, byte opcode)
            {
                SenderSteamId = senderSteamId;
                Opcode = opcode;
            }

            public ulong SenderSteamId { get; }
            public byte Opcode { get; }

            public bool Equals(FaultKey other)
            {
                return SenderSteamId == other.SenderSteamId &&
                    Opcode == other.Opcode;
            }

            public override bool Equals(object obj)
            {
                return obj is FaultKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return (SenderSteamId.GetHashCode() * 397) ^ Opcode;
                }
            }
        }

        private readonly int maxEntries;
        private readonly float intervalSeconds;
        private readonly Dictionary<FaultKey, float> nextLogAt =
            new Dictionary<FaultKey, float>();
        private float windowStartedAt;
        private int windowLogs;

        public ReceiveFaultThrottle(int maxEntries, float intervalSeconds)
        {
            if (maxEntries < 1 || !(intervalSeconds > 0f) || float.IsInfinity(intervalSeconds))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxEntries),
                    "Throttle bounds must be positive.");
            }
            this.maxEntries = maxEntries;
            this.intervalSeconds = intervalSeconds;
        }

        public int Count => nextLogAt.Count;

        /// <summary>
        /// True when this key may log now. The first fault for a key always logs;
        /// repeats inside the interval are suppressed.
        /// </summary>
        public bool ShouldLog(byte opcode, ulong senderSteamId, float now)
        {
            if (float.IsNaN(now) || float.IsInfinity(now))
                return false;
            if (now < windowStartedAt || now - windowStartedAt >= intervalSeconds)
            {
                windowStartedAt = now;
                windowLogs = 0;
            }
            var key = new FaultKey(senderSteamId, opcode);
            if (nextLogAt.TryGetValue(key, out float next) && now < next)
                return false;
            // Rotating through more keys than the table can hold must not turn
            // every packet into a log write by repeatedly evicting its throttle.
            if (windowLogs >= maxEntries)
                return false;

            if (!nextLogAt.ContainsKey(key) && nextLogAt.Count >= maxEntries)
                EvictOldest();
            nextLogAt[key] = now + intervalSeconds;
            windowLogs++;
            return true;
        }

        public void Clear()
        {
            nextLogAt.Clear();
            windowStartedAt = 0f;
            windowLogs = 0;
        }

        private void EvictOldest()
        {
            bool found = false;
            FaultKey oldestKey = default(FaultKey);
            float oldestAt = 0f;
            foreach (KeyValuePair<FaultKey, float> pair in nextLogAt)
            {
                if (!found || pair.Value < oldestAt)
                {
                    found = true;
                    oldestKey = pair.Key;
                    oldestAt = pair.Value;
                }
            }
            if (found)
                nextLogAt.Remove(oldestKey);
        }
    }
}
