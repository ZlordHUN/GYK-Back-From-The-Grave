using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Who counts for a session-wide vote such as the host's sleep quorum: every
    /// member Steam lists, except one whose session this peer has already
    /// released. Steam keeps a silently lost member listed until its own, much
    /// longer, timeout, while the shared release has already dropped that
    /// member's state; letting it count would hold the vote for a player who can
    /// no longer answer. A member that rejoins is armed again by the release
    /// ledger and counts again.
    /// </summary>
    internal static class CountedSessionMembers
    {
        /// <summary>
        /// Collects the listed members that count, skipping the null ID and every
        /// released member. False when nobody counts, so a caller never evaluates
        /// a vote over an empty party.
        /// </summary>
        internal static bool TryCollect(int listedCount, Func<int, ulong> listedAt,
            Func<ulong, bool> isReleased, out HashSet<ulong> members)
        {
            members = new HashSet<ulong>();
            if (listedCount <= 0 || listedAt == null || isReleased == null)
                return false;
            for (int i = 0; i < listedCount; i++)
            {
                ulong member = listedAt(i);
                if (member == 0UL || isReleased(member))
                    continue;
                members.Add(member);
            }
            return members.Count > 0;
        }
    }
}
