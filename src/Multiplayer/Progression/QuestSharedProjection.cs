using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Admission proof only: the established merge must retain no facts which
    /// differ from the offered baseline. Publication still uses the exact offer
    /// order and explicit Unknown records, not this comparison's normalization.
    /// </summary>
    internal static class QuestSharedProjection
    {
        internal static bool SameFacts(QuestSnapshot merged, QuestSnapshot offered)
        {
            if (merged == null || offered == null || merged.Npcs.Count != offered.Npcs.Count ||
                merged.ActiveQuests.Count != offered.ActiveQuests.Count) return false;
            var npcs = new Dictionary<string, QuestNpcSnapshot>(StringComparer.Ordinal);
            foreach (var npc in merged.Npcs) npcs.Add(npc.NpcId, npc);
            foreach (var npc in offered.Npcs)
            {
                if (!npcs.TryGetValue(npc.NpcId, out var other)) return false;
                var tasks = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var task in other.Tasks)
                    if (task.State != 2) tasks.Add(task.Id, task.State);
                foreach (var task in npc.Tasks)
                {
                    // Native KnownNPC.GetQuestState returns Unknown for a
                    // missing task. No other task-state equivalence is allowed.
                    if (task.State == 2) continue;
                    if (!tasks.TryGetValue(task.Id, out int state) || state != task.State) return false;
                    tasks.Remove(task.Id);
                }
                if (tasks.Count != 0) return false;
            }
            var quests = new Dictionary<string, QuestActiveSnapshot>(StringComparer.Ordinal);
            foreach (var quest in merged.ActiveQuests) quests.Add(quest.QuestId, quest);
            foreach (var quest in offered.ActiveQuests)
                if (!quests.TryGetValue(quest.QuestId, out var other) || other.State != quest.State ||
                    other.StartTime != quest.StartTime) return false;
            return SameIds(merged.SucceededQuests, offered.SucceededQuests) &&
                SameIds(merged.FailedQuests, offered.FailedQuests) &&
                SameIds(merged.ExecutedQuests, offered.ExecutedQuests);
        }

        private static bool SameIds(IList<string> left, IList<string> right) =>
            left.Count == right.Count && new HashSet<string>(left, StringComparer.Ordinal).SetEquals(right);
    }
}
