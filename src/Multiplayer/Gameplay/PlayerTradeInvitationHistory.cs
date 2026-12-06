using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Bounded, non-evicting invitation identities for one application epoch.
    /// A delayed Invite must never reopen an ID already seen by this participant.
    /// The manager authenticates the epoch and host; this is not a wire epoch gate.
    /// </summary>
    internal sealed class PlayerTradeInvitationHistory
    {
        private readonly HashSet<ulong> sessions = new HashSet<ulong>();
        private readonly int maximumEntries;

        public ulong Epoch { get; }
        public int Count => sessions.Count;

        public PlayerTradeInvitationHistory(ulong epoch, int maximumEntries = 4096)
        {
            if (epoch == 0)
                throw new ArgumentOutOfRangeException(nameof(epoch));
            if (maximumEntries <= 0)
                throw new ArgumentOutOfRangeException(nameof(maximumEntries));
            Epoch = epoch;
            this.maximumEntries = maximumEntries;
        }

        public bool Contains(ulong sessionId) => sessions.Contains(sessionId);

        public bool TryRemember(ulong sessionId)
        {
            if (sessionId == 0 || sessions.Count >= maximumEntries)
                return false;
            return sessions.Add(sessionId);
        }
    }
}
