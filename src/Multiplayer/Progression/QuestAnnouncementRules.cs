using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The pure rules of the host-canonical quest announcements, kept free of
    /// the game so the portable suites can run them. The sender check itself is
    /// OpcodeOwnershipPolicy.CanApplyHostCanonical; these answer which subtypes
    /// it governs and whether a refusal line is still due.
    /// </summary>
    public static class QuestAnnouncementRules
    {
        /// <summary>
        /// True for the quest subtypes only the session's host may send: the task state (1) and the committed start
        /// (4) and end (5). The full snapshot (0) has its own receive path, and the met-NPC and remove-NPC events (2 and
        /// 3) stay peer broadcasts.
        /// </summary>
        public static bool IsHostAnnounced(byte subtype)
        {
            return subtype == QuestLegacyLaneMap.TaskState ||
                subtype == QuestLegacyLaneMap.QuestStart ||
                subtype == QuestLegacyLaneMap.QuestEnd;
        }

        /// <summary>
        /// True exactly once per peer: the first refused frame of a peer in a session earns one log line, and later
        /// refusals from that peer earn none. The set is the caller's, and is cleared with the session.
        /// </summary>
        public static bool ClaimRefusalLine(HashSet<ulong> loggedPeers, ulong peerSteamId)
        {
            if (loggedPeers == null)
                throw new ArgumentNullException(nameof(loggedPeers));
            return loggedPeers.Add(peerSteamId);
        }
    }
}
