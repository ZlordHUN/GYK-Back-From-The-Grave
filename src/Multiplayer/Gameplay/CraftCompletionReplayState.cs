using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal struct CraftCompletionReplayKey : IEquatable<CraftCompletionReplayKey>
    {
        internal readonly ulong ActorSteamId;
        internal readonly long UniqueId;
        internal readonly uint Revision;
        internal readonly string CraftId;
        // Phase B STORY-03 (B4): one completion is one iteration of one start. Two iterations of one lease differ here.
        internal readonly ulong OperationId;
        internal readonly ushort Iteration;

        internal CraftCompletionReplayKey(ulong actorSteamId, long uniqueId, uint revision, string craftId,
            ulong operationId, ushort iteration)
        {
            ActorSteamId = actorSteamId;
            UniqueId = uniqueId;
            Revision = revision;
            CraftId = craftId;
            OperationId = operationId;
            Iteration = iteration;
        }

        // A revision-zero key is valid only when it names its operation (operation identity); a legacy revision-zero completion has no key.
        internal bool IsValid => ActorSteamId != 0 && UniqueId > 0 && (Revision != 0 || OperationId != 0UL) &&
            Revision != uint.MaxValue && !string.IsNullOrEmpty(CraftId) && CraftId.Length <= 1024 &&
            OperationId != 0UL && Iteration >= 1 && Iteration <= CraftEventCodec.MaxCompletionIteration;

        public bool Equals(CraftCompletionReplayKey other) =>
            ActorSteamId == other.ActorSteamId && UniqueId == other.UniqueId &&
            Revision == other.Revision && string.Equals(CraftId, other.CraftId, StringComparison.Ordinal) &&
            OperationId == other.OperationId && Iteration == other.Iteration;

        public override bool Equals(object obj) => obj is CraftCompletionReplayKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = ActorSteamId.GetHashCode();
                hash = hash * 397 ^ UniqueId.GetHashCode();
                hash = hash * 397 ^ Revision.GetHashCode();
                hash = hash * 397 ^ OperationId.GetHashCode();
                hash = hash * 397 ^ Iteration.GetHashCode();
                return hash * 397 ^ (CraftId == null ? 0 : StringComparer.Ordinal.GetHashCode(CraftId));
            }
        }
    }

    // Attempted bookkeeping, not successful delivery or an operation receipt.
    // The exact application tuple retains this ledger. Only its current owner
    // may prune entries after proving their authority can never be reissued.
    internal sealed class CraftCompletionReplayState
    {
        internal const int MaxEntries = 8192;
        // Revision-zero keys (operation identity) have no lease generation to prune them. They live in their own FIFO window,
        // so they never fill the shared table and never refuse a completion. The oldest key is evicted when the window is full:
        // a copy older than the window is not detected. A copy inside the window is refused.
        internal const int MaxZeroWindowEntries = 4096;
        private readonly HashSet<CraftCompletionReplayKey> attempts = new HashSet<CraftCompletionReplayKey>();
        private readonly HashSet<CraftCompletionReplayKey> zeroWindow = new HashSet<CraftCompletionReplayKey>();
        private readonly Queue<CraftCompletionReplayKey> zeroOrder = new Queue<CraftCompletionReplayKey>();
        internal int Count => attempts.Count + zeroWindow.Count;
        internal int ZeroWindowCount => zeroWindow.Count;

        internal bool Contains(CraftCompletionReplayKey key) =>
            key.Revision == 0U ? zeroWindow.Contains(key) : attempts.Contains(key);

        internal bool TryReserve(CraftCompletionReplayKey key)
        {
            if (!key.IsValid) return false;
            if (key.Revision == 0U) return ReserveZero(key);
            if (attempts.Count >= MaxEntries) return false;
            return attempts.Add(key);
        }

        private bool ReserveZero(CraftCompletionReplayKey key)
        {
            if (zeroWindow.Contains(key)) return false;
            if (zeroWindow.Count >= MaxZeroWindowEntries)
                zeroWindow.Remove(zeroOrder.Dequeue());
            zeroOrder.Enqueue(key);
            return zeroWindow.Add(key);
        }

        internal void Prune(Func<CraftCompletionReplayKey, bool> retain)
        {
            if (retain == null || attempts.Count == 0) return;
            var obsolete = new List<CraftCompletionReplayKey>();
            foreach (var key in attempts)
                if (!retain(key)) obsolete.Add(key);
            foreach (var key in obsolete) attempts.Remove(key);
        }
    }
}
