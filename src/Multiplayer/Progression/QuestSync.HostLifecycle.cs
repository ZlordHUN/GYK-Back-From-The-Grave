using System;
using System.Collections.Generic;
using Steamworks;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class QuestSync
    {
        /// <summary>
        /// The sync-enable hook: the host rebuilds its quest ledger at each enable.
        /// </summary>
        partial void AdoptHostQuestLedgerAtEnable()
        {
            hostQuestLedgerBuiltFor = null;
            hostQuestLedgerRefusedFor = null;
            nextHostQuestLedgerBuildAt = 0f;
            if (IsHost)
                TryAdoptHostQuestLedger();
        }

        /// <summary>The composition whose ledger was last built from the host's lists.</summary>
        private HostCommandComposition hostQuestLedgerBuiltFor;

        /// <summary>The composition that refused the host's lists; it is not asked again.</summary>
        private HostCommandComposition hostQuestLedgerRefusedFor;

        private float nextHostQuestLedgerBuildAt;

        /// <summary>
        /// Builds the current composition's quest ledger from the host's lists once the game is running. Sync enable
        /// and the lobby's composition start both run before the native game start, when the lists cannot be read;
        /// an unbuilt ledger answers every member's quest start and end as unknown, so no member can start a quest.
        /// Called each frame while the game runs; tries at most once a second until built or refused.
        /// </summary>
        partial void BuildHostQuestLedgerOnceStarted()
        {
            if (!IsHost || !MainGame.game_started)
                return;
            HostCommandComposition composition = HostCommandComposition.Current;
            if (composition == null || ReferenceEquals(composition, hostQuestLedgerBuiltFor) ||
                ReferenceEquals(composition, hostQuestLedgerRefusedFor))
                return;
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < nextHostQuestLedgerBuildAt)
                return;
            nextHostQuestLedgerBuildAt = now + 1f;
            TryAdoptHostQuestLedger();
        }

        /// <summary>
        /// Rebuilds the host's quest ledger from its native quest lists (the
        /// five lists of today's snapshot), at each host sync enable (a session
        /// start and a load), at the lobby's composition start, and once the game
        /// is running if both came too early. False when the composition is not
        /// current, the game is not running, or the lists are refused.
        /// </summary>
        internal bool TryAdoptHostQuestLedger()
        {
            HostCommandComposition composition = HostCommandComposition.Current;
            if (!IsHost || composition == null ||
                !QuestSnapshotState.TryCapture(0u, out QuestSnapshotState capture))
                return false;

            QuestSnapshot snapshot = capture.Snapshot;
            var active = new List<QuestLegacyActiveQuest>(snapshot.ActiveQuests.Count);
            foreach (QuestActiveSnapshot quest in snapshot.ActiveQuests)
                active.Add(new QuestLegacyActiveQuest(quest.QuestId, quest.State, quest.StartTime));

            var npcs = new List<QuestLegacyNpc>(snapshot.Npcs.Count);
            foreach (QuestNpcSnapshot npc in snapshot.Npcs)
            {
                var tasks = new List<QuestLegacyTask>(npc.Tasks.Count);
                foreach (QuestTaskSnapshot task in npc.Tasks)
                    tasks.Add(new QuestLegacyTask(task.Id, task.State));
                npcs.Add(new QuestLegacyNpc(npc.NpcId, tasks));
            }

            bool adopted = composition.TryAdoptQuestLists(
                active,
                new List<string>(snapshot.SucceededQuests),
                new List<string>(snapshot.FailedQuests),
                new List<string>(snapshot.ExecutedQuests),
                npcs,
                StoryCatalogRuntime.GetCatalogQuestIds(),
                StoryCatalogRuntime.IsOneTimeCatalogQuest,
                out bool _);
            if (!adopted)
            {
                hostQuestLedgerRefusedFor = composition;
                CoopMod.Logger.LogWarning($"{LogPrefix} The host's quest ledger was not rebuilt from its lists");
                return false;
            }

            hostQuestLedgerBuiltFor = composition;
            CoopMod.Logger.LogInfo(
                $"{LogPrefix} The host's quest ledger was built from its lists: active={active.Count} " +
                $"succeeded={snapshot.SucceededQuests.Count} failed={snapshot.FailedQuests.Count} npcs={npcs.Count}");
            return true;
        }

        /// <summary>
        /// Records the host's own native start or end, which ran outside the quest routes, in the host-local ledger as
        /// host-originated. Idempotent. False when this game is not the host or no composition is current.
        /// </summary>
        internal bool RecordHostNativeQuestLifecycle(string questId, bool ended, bool succeeded)
        {
            if (!IsHost)
                return false;
            QuestLifecycleOutcome outcome = !ended
                ? QuestLifecycleOutcome.None
                : succeeded ? QuestLifecycleOutcome.Success : QuestLifecycleOutcome.Failure;
            return HostCommandComposition.RecordHostNativeQuest(questId, outcome);
        }

        /// <summary>
        /// Records a task state the host's own game set natively, in the host-local ledger, as host-originated.
        /// Idempotent. False when this game is not the host, the state is undefined, or no composition is current.
        /// </summary>
        internal bool RecordHostNativeTaskState(string npcId, string taskId, int nativeState)
        {
            if (!IsHost || !QuestTaskPolicy.TryFromNative(nativeState, out QuestTaskState state))
                return false;
            return HostCommandComposition.RecordHostNativeQuestTask(npcId, taskId, state);
        }

        /// <summary>
        /// Applies one committed host task update to the native game through the path the legacy receive handler
        /// uses (HandleTaskState, under the remote-apply guard), so the native set does not broadcast it again. The
        /// caller announces the commit on subtype 1 whether or not the native set took effect. True when the native
        /// game shows the task in the state the command gave it.
        /// </summary>
        internal bool TryApplyHostTaskState(string npcId, string taskId, int nativeState)
        {
            if (!IsHost || !IsOnline || !IsStateReceiverReady || GlobalRemoteApplyActive ||
                handlingFullSnapshot || capturingFullSnapshot || dispatchingFullSnapshot || reconcilingSnapshot ||
                handlingQuestEvent || dispatchingQuestEvent)
                return false;

            handlingQuestEvent = true;
            try
            {
                var target = new QuestEventTarget();
                if (!target.IsCurrent() || !TryCaptureQuestContext(true, out var context) ||
                    !context.IsCurrent() || !target.IsNativeShapeCurrent())
                    return false;

                var continuation = new QuestEventContinuation(context, target);
                var incoming = new QuestEvent(SubTaskState, 0u, npcId, taskId, nativeState, false);
                HandleTaskState(incoming, CSteamID.Nil, continuation);
                if (!continuation.IsCurrent())
                    return false;

                KnownNPC npc = target.FindNpc(npcId);
                return npc != null && (int)npc.GetQuestState(taskId) == nativeState;
            }
            catch (Exception ex)
            {
                WarnQuestSnapshot("Host task state application stopped: " + ex.Message);
                return false;
            }
            finally
            {
                handlingQuestEvent = false;
            }
        }

        /// <summary>
        /// Applies one committed host quest command to the native game through
        /// the path the legacy receive handlers use (HandleQuestStart and
        /// HandleQuestEnd, with a fresh continuation). Native's own start and
        /// end hooks do not run, so nothing is broadcast here: the legacy
        /// broadcast of the sender stays as it is. True when the native game
        /// shows the quest in the state the command gave it.
        /// </summary>
        internal bool TryApplyHostQuestLifecycle(bool start, string questId, bool succeeded)
        {
            return IsHost && ApplyQuestLifecycleObserver(true, start, questId, succeeded);
        }

        /// <summary>
        /// Applies one host announcement on a member through the same observer path, for a held announcement whose
        /// member's own request was not committed. The native start or end does not run here. False on the host.
        /// </summary>
        internal bool TryApplyObserverQuestLifecycle(bool start, string questId, bool succeeded)
        {
            return !IsHost && ApplyQuestLifecycleObserver(false, start, questId, succeeded);
        }

        private bool ApplyQuestLifecycleObserver(bool host, bool start, string questId, bool succeeded)
        {
            if (!IsOnline || !IsStateReceiverReady || GlobalRemoteApplyActive ||
                handlingFullSnapshot || capturingFullSnapshot || dispatchingFullSnapshot || reconcilingSnapshot ||
                handlingQuestEvent || dispatchingQuestEvent)
                return false;

            handlingQuestEvent = true;
            try
            {
                var target = new QuestEventTarget();
                if (!target.IsCurrent() || !TryCaptureQuestContext(host, out var context) ||
                    !context.IsCurrent() || !target.IsNativeShapeCurrent())
                    return false;

                var continuation = new QuestEventContinuation(context, target);
                var incoming = new QuestEvent(start ? SubQuestStart : SubQuestEnd, 0u, questId, null, 0, succeeded);
                if (start)
                    HandleQuestStart(incoming, CSteamID.Nil, continuation);
                else
                    HandleQuestEnd(incoming, CSteamID.Nil, continuation);

                QuestSystem quests = target.Quests;
                if (quests == null || !continuation.IsCurrent())
                    return false;
                if (start)
                    return quests.IsQuestCurrent(questId);
                return succeeded ? quests.IsQuestSucced(questId) : quests.IsQuestFaild(questId);
            }
            catch (Exception ex)
            {
                WarnQuestSnapshot("Host quest command application stopped: " + ex.Message);
                return false;
            }
            finally
            {
                handlingQuestEvent = false;
            }
        }
    }
}
