using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The catalog seam of the quest trigger reader, over the story catalog.
    /// A quest the catalog does not hold, or an achievement, is not a quest
    /// here.
    /// </summary>
    internal sealed class StoryQuestTriggerCatalog : IQuestTriggerCatalog
    {
        public bool TryGetDefinition(string questId, out QuestTriggerDefinition definition)
        {
            definition = null;
            if (!StoryCatalogRuntime.TryGetQuestTriggerTexts(
                    questId,
                    out string startTrigger,
                    out string successTrigger,
                    out string failTrigger,
                    out KeyValuePair<string, string>[] parameterOwnership))
                return false;

            definition = new QuestTriggerDefinition(startTrigger, successTrigger, failTrigger, parameterOwnership);
            return true;
        }
    }

    /// <summary>
    /// The parameter seam of the quest trigger reader, over the host's own
    /// character. Native Ppar reads WorldGameObject.GetParam of the player, so
    /// this reads the same number. It answers only for the host's character and
    /// only while the game runs; any other character is refused.
    /// </summary>
    internal sealed class HostPlayerParameterSource : IQuestParameterSource
    {
        public bool TryReadParameter(string characterId, string parameterKey, out float value)
        {
            value = 0f;
            string host = HostCharacterId();
            if (host == null || characterId == null || !string.Equals(characterId, host, StringComparison.Ordinal) ||
                parameterKey == null || !MainGame.game_started)
                return false;

            WorldGameObject player = MainGame.me?.player;
            if (player == null)
                return false;

            value = player.GetParam(parameterKey, 0f);
            return true;
        }

        /// <summary>The host's own Steam ID as a character id, or null when Steam is not running.</summary>
        internal static string HostCharacterId()
        {
            if (!SteamManager.Initialized)
                return null;
            return SteamUser.GetSteamID().m_SteamID.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// The native side of a committed quest command: the host applies the quest
    /// through QuestSync, once per commit.
    /// </summary>
    internal sealed class HostQuestNativeEffects : IQuestLifecycleEffects
    {
        public void ApplyCommitted(QuestLifecycleCommandRoute route, string questId, QuestLifecycleOutcome outcome)
        {
            bool start = route == QuestLifecycleCommandRoute.Start;
            bool succeeded = outcome == QuestLifecycleOutcome.Success;
            QuestSync sync = QuestSync.Instance;
            if (sync == null || !sync.TryApplyHostQuestLifecycle(start, questId, succeeded))
                CoopMod.Logger.LogWarning("[QuestLifecycle] Committed " + route + " did not reach the native game: quest=" + questId);

            // The commit is announced to the members whether or not the host's own game took it: the ledger has
            // committed, and each member applies the announcement once.
            if (sync == null)
                return;
            if (start)
                sync.SendQuestStartEvent(questId);
            else
                sync.SendQuestEndEvent(questId, succeeded);
        }
    }

    /// <summary>
    /// The native side of a committed task update: the host applies the task through QuestSync, once per commit,
    /// and announces it on subtype 1 whether or not the host's own game took it.
    /// </summary>
    internal sealed class HostQuestTaskStateEffects : IQuestTaskStateEffects
    {
        public void ApplyCommitted(string npcId, string taskId, QuestTaskState state)
        {
            QuestSync sync = QuestSync.Instance;
            if (sync == null || !QuestTaskPolicy.TryToNative(state, out int nativeState))
            {
                CoopMod.Logger.LogWarning("[QuestTaskState] Committed task did not reach the native game: npc=" + npcId + " task=" + taskId);
                return;
            }

            if (!sync.TryApplyHostTaskState(npcId, taskId, nativeState))
                CoopMod.Logger.LogWarning("[QuestTaskState] Committed task did not reach the native game: npc=" + npcId + " task=" + taskId);
            sync.SendTaskStateEvent(npcId, taskId, nativeState);
        }
    }

    /// <summary>The live quest route sources the host composition is built with.</summary>
    internal static class QuestHostSeams
    {
        internal static QuestLifecycleRouteSources Live()
        {
            return new QuestLifecycleRouteSources(
                new StoryQuestTriggerCatalog(),
                new HostPlayerParameterSource(),
                HostPlayerParameterSource.HostCharacterId,
                new HostQuestNativeEffects(),
                new HostQuestTaskStateEffects());
        }
    }
}
