using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Identity high-water marks only. No active lease, native continuation or
    // right to mutate a workstation survives here. Owned by the exact retained
    // application tuple alongside its snapshot/event sequence fences.
    internal sealed class CraftAuthorityIdentityState
    {
        internal const int MaxTrackedStations = 16384;
        internal readonly Dictionary<long, uint> StationLeaseRevisions = new Dictionary<long, uint>();
        internal uint LastRequestId { get; private set; }
        // Phase B STORY-03 (B3): the client's operation ids. Seeded per process, so a game that restarts in the same
        // host session does not start again at the ids it already used.
        private ulong lastOperationId = SeedOperationIds();

        internal uint AdvanceLeaseRevision(long uniqueId)
        {
            if (uniqueId <= 0) return uint.MaxValue;
            bool known = StationLeaseRevisions.TryGetValue(uniqueId, out uint revision);
            if (!known && StationLeaseRevisions.Count >= MaxTrackedStations) return uint.MaxValue;
            // MaxValue is a permanent exhausted tombstone, never a granted
            // version and never allowed to wrap into legacy revision zero.
            if (revision < uint.MaxValue) revision++;
            StationLeaseRevisions[uniqueId] = revision;
            return revision;
        }

        internal bool TryAllocateLease(long uniqueId, out uint revision)
        {
            revision = AdvanceLeaseRevision(uniqueId);
            return revision != uint.MaxValue;
        }

        internal bool TryAllocateRequest(out uint requestId)
        {
            requestId = 0;
            if (LastRequestId == uint.MaxValue) return false;
            requestId = ++LastRequestId;
            return true;
        }

        // A nonzero operation id; 0 is never allocated (it means none on the wire).
        internal bool TryAllocateOperation(out ulong operationId)
        {
            operationId = 0UL;
            if (lastOperationId == ulong.MaxValue) return false;
            operationId = ++lastOperationId;
            return true;
        }

        private static ulong SeedOperationIds() => (ulong)(BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(), 0) | 1U) << 32;
    }
}
