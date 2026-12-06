using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>Outcome of admitting one incomplete receive allocation.</summary>
    public enum IncompleteReceiveAdmission
    {
        /// <summary>The transfer may reserve its announced bytes.</summary>
        Accept,

        /// <summary>
        /// The same key restarted. The caller must release the previous
        /// allocation before installing the new one.
        /// </summary>
        Replaced,

        /// <summary>The announced size is outside the per-transfer bound.</summary>
        RefusedPerTransfer,

        /// <summary>The owner or transfer identity is zero.</summary>
        RefusedInvalidKey,

        /// <summary>The process-wide concurrent allocation bound is reached.</summary>
        RefusedConcurrent,

        /// <summary>The owning peer's concurrent allocation bound is reached.</summary>
        RefusedPeerConcurrent,

        /// <summary>The process-wide reserved-byte bound would be exceeded.</summary>
        RefusedReservedBytes
    }

    /// <summary>
    /// Hard admission bounds for incomplete receive allocations. They are
    /// deliberately conservative: a peer that restarts or abandons transfers must
    /// not be able to reserve unbounded memory before any payload is validated.
    /// </summary>
    public sealed class IncompleteReceiveLimits
    {
        public static readonly IncompleteReceiveLimits Default = new IncompleteReceiveLimits(
            maxConcurrent: 8,
            maxConcurrentPerPeer: 2,
            maxTotalBytes: 32 * 1024 * 1024,
            maxReservedBytes: 96L * 1024 * 1024,
            maxIdleSeconds: 20f,
            maxAgeSeconds: 90f);

        public IncompleteReceiveLimits(
            int maxConcurrent,
            int maxConcurrentPerPeer,
            int maxTotalBytes,
            long maxReservedBytes,
            float maxIdleSeconds,
            float maxAgeSeconds)
        {
            if (maxConcurrent < 1 || maxConcurrentPerPeer < 1 ||
                maxConcurrentPerPeer > maxConcurrent ||
                maxTotalBytes < 1 || maxReservedBytes < maxTotalBytes ||
                !(maxIdleSeconds > 0f) || !(maxAgeSeconds > 0f) ||
                maxAgeSeconds < maxIdleSeconds)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maxConcurrent),
                    "Incomplete-receive limits must be positive and internally consistent.");
            }

            MaxConcurrent = maxConcurrent;
            MaxConcurrentPerPeer = maxConcurrentPerPeer;
            MaxTotalBytes = maxTotalBytes;
            MaxReservedBytes = maxReservedBytes;
            MaxIdleSeconds = maxIdleSeconds;
            MaxAgeSeconds = maxAgeSeconds;
        }

        public int MaxConcurrent { get; }
        public int MaxConcurrentPerPeer { get; }
        public int MaxTotalBytes { get; }
        public long MaxReservedBytes { get; }
        public float MaxIdleSeconds { get; }
        public float MaxAgeSeconds { get; }
    }

    /// <summary>One reserved incomplete receive, as the caller stored it.</summary>
    public readonly struct IncompleteReceiveEntry
    {
        public ulong OwnerSteamId { get; }
        public ulong TransferId { get; }
        public int TotalBytes { get; }
        public float StartedAt { get; }
        public float LastProgressAt { get; }

        public IncompleteReceiveEntry(
            ulong ownerSteamId,
            ulong transferId,
            int totalBytes,
            float startedAt,
            float lastProgressAt)
        {
            OwnerSteamId = ownerSteamId;
            TransferId = transferId;
            TotalBytes = totalBytes;
            StartedAt = startedAt;
            LastProgressAt = lastProgressAt;
        }
    }

    /// <summary>
    /// Reservation and expiry accounting for incomplete receive allocations.
    /// The tracker never owns payload buffers: it decides what a caller may
    /// reserve, and reports which reservations must be released. That keeps the
    /// memory bound auditable independently of the payload format.
    /// </summary>
    public sealed class IncompleteReceiveTracker
    {
        private readonly struct TransferKey : IEquatable<TransferKey>
        {
            public TransferKey(ulong ownerSteamId, ulong transferId)
            {
                OwnerSteamId = ownerSteamId;
                TransferId = transferId;
            }

            public ulong OwnerSteamId { get; }
            public ulong TransferId { get; }

            public bool Equals(TransferKey other)
            {
                return OwnerSteamId == other.OwnerSteamId &&
                    TransferId == other.TransferId;
            }

            public override bool Equals(object obj)
            {
                return obj is TransferKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return (OwnerSteamId.GetHashCode() * 397) ^
                        TransferId.GetHashCode();
                }
            }
        }

        private readonly IncompleteReceiveLimits limits;
        private readonly Dictionary<TransferKey, IncompleteReceiveEntry> entries =
            new Dictionary<TransferKey, IncompleteReceiveEntry>();
        private readonly List<TransferKey> expiredScratch = new List<TransferKey>();

        public IncompleteReceiveTracker(IncompleteReceiveLimits limits)
        {
            this.limits = limits ??
                throw new ArgumentNullException(nameof(limits));
        }

        public IncompleteReceiveLimits Limits => limits;
        public int Count => entries.Count;
        public long ReservedBytes { get; private set; }

        /// <summary>
        /// Reserves one announced transfer. A restart of the same key replaces
        /// the previous reservation and reports the released entry so the caller
        /// can free its old allocation.
        /// </summary>
        public IncompleteReceiveAdmission TryBegin(
            ulong ownerSteamId,
            ulong transferId,
            int totalBytes,
            float now,
            out IncompleteReceiveEntry replaced)
        {
            replaced = default(IncompleteReceiveEntry);
            if (ownerSteamId == 0UL || transferId == 0UL)
                return IncompleteReceiveAdmission.RefusedInvalidKey;
            if (totalBytes < 1 || totalBytes > limits.MaxTotalBytes)
                return IncompleteReceiveAdmission.RefusedPerTransfer;

            var key = new TransferKey(ownerSteamId, transferId);
            if (entries.TryGetValue(key, out IncompleteReceiveEntry existing))
            {
                // A restart is charged like a fresh reservation so a peer cannot
                // grow its allocation past the reserved-byte bound by re-beginning.
                if (ReservedBytes - existing.TotalBytes + totalBytes >
                    limits.MaxReservedBytes)
                {
                    return IncompleteReceiveAdmission.RefusedReservedBytes;
                }
                replaced = existing;
                ReservedBytes -= existing.TotalBytes;
                entries[key] = new IncompleteReceiveEntry(
                    ownerSteamId, transferId, totalBytes, now, now);
                ReservedBytes += totalBytes;
                return IncompleteReceiveAdmission.Replaced;
            }

            if (entries.Count >= limits.MaxConcurrent)
                return IncompleteReceiveAdmission.RefusedConcurrent;
            if (CountForPeer(ownerSteamId) >= limits.MaxConcurrentPerPeer)
            {
                return IncompleteReceiveAdmission.RefusedPeerConcurrent;
            }
            if (ReservedBytes + totalBytes > limits.MaxReservedBytes)
                return IncompleteReceiveAdmission.RefusedReservedBytes;

            entries.Add(key, new IncompleteReceiveEntry(
                ownerSteamId, transferId, totalBytes, now, now));
            ReservedBytes += totalBytes;
            return IncompleteReceiveAdmission.Accept;
        }

        /// <summary>Marks progress; false when the reservation is not held.</summary>
        public bool TryProgress(ulong ownerSteamId, ulong transferId, float now)
        {
            var key = new TransferKey(ownerSteamId, transferId);
            if (!entries.TryGetValue(key, out IncompleteReceiveEntry entry))
                return false;
            entries[key] = new IncompleteReceiveEntry(
                entry.OwnerSteamId, entry.TransferId, entry.TotalBytes,
                entry.StartedAt, now);
            return true;
        }

        /// <summary>Releases one reservation, whether or not it completed.</summary>
        public bool Complete(ulong ownerSteamId, ulong transferId)
        {
            var key = new TransferKey(ownerSteamId, transferId);
            if (!entries.TryGetValue(key, out IncompleteReceiveEntry entry))
                return false;
            entries.Remove(key);
            ReservedBytes -= entry.TotalBytes;
            return true;
        }

        /// <summary>
        /// Releases reservations that made no progress within the idle bound or
        /// exceeded the absolute age bound. The caller owns the released payloads
        /// and must drop them.
        /// </summary>
        public int ExpireStale(
            float now,
            List<IncompleteReceiveEntry> expired)
        {
            if (expired == null)
                throw new ArgumentNullException(nameof(expired));
            expiredScratch.Clear();
            foreach (KeyValuePair<TransferKey, IncompleteReceiveEntry> pair in entries)
            {
                IncompleteReceiveEntry entry = pair.Value;
                if (now - entry.LastProgressAt > limits.MaxIdleSeconds ||
                    now - entry.StartedAt > limits.MaxAgeSeconds)
                {
                    expiredScratch.Add(pair.Key);
                }
            }

            for (int i = 0; i < expiredScratch.Count; i++)
            {
                IncompleteReceiveEntry entry = entries[expiredScratch[i]];
                entries.Remove(expiredScratch[i]);
                ReservedBytes -= entry.TotalBytes;
                expired.Add(entry);
            }
            return expiredScratch.Count;
        }

        public bool TryGet(
            ulong ownerSteamId,
            ulong transferId,
            out IncompleteReceiveEntry entry)
        {
            return entries.TryGetValue(
                new TransferKey(ownerSteamId, transferId), out entry);
        }

        public void Clear()
        {
            entries.Clear();
            ReservedBytes = 0L;
            expiredScratch.Clear();
        }

        private int CountForPeer(ulong ownerSteamId)
        {
            int count = 0;
            foreach (KeyValuePair<TransferKey, IncompleteReceiveEntry> pair in entries)
            {
                if (pair.Key.OwnerSteamId == ownerSteamId)
                    count++;
            }
            return count;
        }
    }
}
