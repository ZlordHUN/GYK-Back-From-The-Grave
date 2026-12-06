using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Lets the retained NPC observation store take part in the shared peer
    /// release hub. A departed peer, a stale admission or a whole session
    /// releases that peer's retained records here, in the same fan-out as the
    /// other peer-owned stores. The selected native presentation is not held
    /// here; its owner is cleaned up by the NPC interaction departure path.
    /// </summary>
    internal sealed class RetainedNpcObservationHubStore : IPeerSessionRecords
    {
        private readonly RetainedNpcObservationRuntime runtime;

        internal RetainedNpcObservationHubStore(RetainedNpcObservationRuntime runtime)
        {
            this.runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        }

        public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            return runtime.RetireOwner(steamId);
        }

        public int ReleaseAll(PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            int count = runtime.Count;
            runtime.Clear();
            return count;
        }

        public int ReleaseStale(
            Func<PeerSessionKey, bool> isCurrent,
            PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (isCurrent == null)
                throw new ArgumentNullException(nameof(isCurrent));
            return runtime.RetireOwnersNotCurrent(isCurrent);
        }
    }
}
