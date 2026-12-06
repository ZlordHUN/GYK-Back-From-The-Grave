using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Host-side follow-up to three story Flow nodes that write a save list or a
    /// world object's event list directly, past the native method the sync hooks
    /// watch. Each helper runs the same native list operation, then tells the
    /// existing lane. The lanes are host-only: a member's own story write is not
    /// announced here, and members apply only what the host sends.
    /// </summary>
    internal static class StoryFlowSharedWrites
    {
        /// <summary>A removal is announced only by the host, and only when it removed something.</summary>
        internal static bool ShouldAnnounceRemoval(bool removed, bool isHost) => removed && isHost;

        /// <summary>
        /// Native: <c>MainGame.me.save.black_list_of_phrases.Remove(phrase)</c>. The
        /// tech lane is marked after a successful removal; the mark itself is
        /// host-only and is sent with the next snapshot.
        /// </summary>
        internal static bool RemoveBlacklistedPhrase(List<string> blacklist, string phraseId, Action markTechDirty)
        {
            bool removed = blacklist.Remove(phraseId);
            if (removed && markTechDirty != null) markTechDirty();
            return removed;
        }

        /// <summary>
        /// Native: <c>save.completed_one_time_crafts.Add(craft)</c>. The list is
        /// taken only for this write, so the tech lane is marked in the same
        /// synchronous call, before the native Add.
        /// </summary>
        internal static List<string> OneTimeCraftsForWrite(List<string> completedCrafts, Action markTechDirty)
        {
            if (completedCrafts != null && markTechDirty != null) markTechDirty();
            return completedCrafts;
        }

        /// <summary>
        /// Native: <c>custom_interaction_events.Remove(event)</c> on a world object.
        /// The announcement receives the result, so a no-op removal sends nothing.
        /// </summary>
        internal static bool RemoveInteractionEvent(List<string> events, string eventId, Action<bool> announce)
        {
            bool removed = events.Remove(eventId);
            if (announce != null) announce(removed);
            return removed;
        }
    }
}
