using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Which peers have already had their session released during this membership,
    /// so the visible lobby leave and a silent liveness loss can both ask for the
    /// same cleanup without performing it twice.
    ///
    /// The ledger is deliberately not a membership list: it only answers "has this
    /// peer already been released since it last entered". A peer that was never
    /// armed is released on the first request, so a member whose entry callback was
    /// never observed (a client's view of the host, for example) is never skipped.
    /// Re-entering the lobby arms the peer again, so the same Steam ID joining a
    /// second time gets its own exactly-once release.
    ///
    /// The table is cleared with the session and holds at most one entry per peer
    /// that left this session and did not rejoin. Should that ever reach its
    /// defensive capacity, only a tombstone proven outside current membership may
    /// be evicted. Without such evidence the session fails closed; a still-listed
    /// lost peer must never regain admission by churning other lobby identities.
    /// </summary>
    public sealed class PeerReleaseLedger
    {
        /// <summary>Defensive cap; cumulative departures may exceed current lobby size.</summary>
        public const int MaxTrackedPeers = 16;

        private readonly HashSet<ulong> released = new HashSet<ulong>();

        /// <summary>Number of released peers remembered, for diagnostics and tests.</summary>
        public int Count => released.Count;
        public bool CapacityExhausted { get; private set; }

        /// <summary>
        /// A peer entered (or re-entered) the lobby, so the next release is a new
        /// one. Arming an unreleased peer is a no-op.
        /// </summary>
        public void Arm(ulong peerId)
        {
            if (peerId != 0UL)
                released.Remove(peerId);
        }

        /// <summary>
        /// True when the caller should release this peer: the first request since it
        /// last entered. False for a repeat, null peer or unsafe capacity exhaustion.
        /// </summary>
        public bool TryBeginRelease(ulong peerId, Func<ulong, bool> isCurrentMember = null)
        {
            if (peerId == 0UL)
                return false;

            if (released.Contains(peerId))
                return false;
            if (CapacityExhausted)
                return false;
            if (released.Count >= MaxTrackedPeers)
            {
                ulong obsolete = 0UL;
                if (isCurrentMember != null)
                {
                    foreach (ulong remembered in released)
                    {
                        if (!isCurrentMember(remembered))
                        {
                            obsolete = remembered;
                            break;
                        }
                    }
                }
                if (obsolete == 0UL)
                {
                    CapacityExhausted = true;
                    return false;
                }
                released.Remove(obsolete);
            }

            return released.Add(peerId);
        }

        /// <summary>True while this peer's cleanup has already been performed.</summary>
        public bool IsReleased(ulong peerId) =>
            peerId != 0UL && (CapacityExhausted || released.Contains(peerId));

        /// <summary>Session teardown: the next session starts with no released peers.</summary>
        public void Clear()
        {
            released.Clear();
            CapacityExhausted = false;
        }
    }
}
