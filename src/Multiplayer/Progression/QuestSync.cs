using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Steamworks;
using UnityEngine;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class QuestSync : PeriodicSyncBehaviour
    {
        public static QuestSync Instance => GetInstance<QuestSync>();

        internal const byte SubFullSync = 0;
        internal const byte SubTaskState = 1;
        internal const byte SubMetNpc = 2;
        internal const byte SubRemoveNpc = 3;
        internal const byte SubQuestStart = 4;
        internal const byte SubQuestEnd = 5;

        protected override string LogPrefix => "[QuestSync]";
        protected override bool UsesSpecializedSequenceCustody => true;
        protected override float SyncIntervalSeconds => 10f;

        protected override void OnPeriodicSyncEnabled()
        {
            nextSnapshotQueueRetryAt = 0f;
            questSequenceMirror = null;
            questSnapshotCycle = new object();
            StoryCatalogRuntime.ResetSession();
            QuestSideEffectSync.ResetSession();
            if (IsHost)
                QuestSideEffectSync.AdoptLegacyStoryGrantReceipts();
            refusedQuestLifecycleFramesFrom.Clear();
            ResetQuestLifecycleRoute();
            AdoptHostQuestLedgerAtEnable();
            QuestSideEffectSync.ReconcileCurrentQuestEffects();
            QuestSideEffectSync.ReconcileSucceededQuestEffects();
            ReconcileCurrentTaskMilestones();
            QuestSideEffectSync.ReconcileCompletedCutscenePersonalItemGrants();
        }

        /// <summary>
        /// The host's quest ledger is rebuilt here at each sync enable. The body
        /// lives in QuestSync.HostLifecycle.cs; a build without that file drops
        /// the call.
        /// </summary>
        partial void AdoptHostQuestLedgerAtEnable();

        protected override void OnSyncDisabled()
        {
            nextSnapshotQueueRetryAt = 0f;
            questSequenceMirror = null;
            questSnapshotCycle = new object();
            StoryCatalogRuntime.ResetSession();
            QuestSideEffectSync.ResetSession();
            refusedQuestLifecycleFramesFrom.Clear();
            ResetQuestLifecycleRoute();
        }

        /// <summary>
        /// The member's quest request. The caller has already stopped the native start or end; the request is sent
        /// by the host command route when its file is built, and nothing is sent otherwise. False when not sent.
        /// </summary>
        internal bool TryRequestMemberQuestLifecycle(bool start, string questId, bool succeeded)
        {
            bool sent = false;
            RequestQuestLifecycleFromMember(start, questId, succeeded, value => sent = value);
            return sent;
        }

        /// <summary>The member's request sender. The body lives in QuestSync.LifecycleRoute.cs.</summary>
        partial void RequestQuestLifecycleFromMember(bool start, string questId, bool succeeded, Action<bool> reportSent);

        /// <summary>Clears the member's per-session quest lifecycle state. The body lives in QuestSync.LifecycleRoute.cs.</summary>
        partial void ResetQuestLifecycleRoute();

        protected override void SubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnQuestSyncReceived -= OnQuestSyncReceived;
                SteamP2PManager.Instance.OnQuestSyncReceived += OnQuestSyncReceived;
            }
        }

        protected override void UnsubscribeEvents()
        {
            if (SteamP2PManager.Instance != null)
            {
                SteamP2PManager.Instance.OnQuestSyncReceived -= OnQuestSyncReceived;
            }
        }

        protected override bool ShouldUpdate() =>
            MainGame.me != null && MainGame.game_started && MainGame.me.save != null;

        protected override void OnPeriodicUpdateTick()
        {
            BuildHostQuestLedgerOnceStarted();
            ProcessMemberStartRetryCandidates();
        }

        /// <summary>The host's ledger build once the game runs. The body lives in QuestSync.HostLifecycle.cs.</summary>
        partial void BuildHostQuestLedgerOnceStarted();

        protected override bool ShouldSend() =>
            MainGame.me != null && MainGame.game_started && MainGame.me.save != null;

        internal static void ApplyTaskMilestones(
            string npcId,
            string taskId,
            KnownNPC.TaskState.State state,
            Func<bool> isCurrent,
            bool liveTransition = false,
            bool recordPersonalReceiptsOnly = false)
        {
            // Fail closed: a pass without its session check writes nothing.
            if (isCurrent == null)
                return;
            var coop = OnlineCoopManager.Instance;
            if (coop == null || !coop.IsOnlineCoopEnabled)
            {
                return;
            }

            // Capture the world this pass applies to. The loop below runs game
            // callbacks between its write groups (catalogued durable effects,
            // personal item grants), and any of them may end the session or
            // replace the save, the player or its data under it. The world-object
            // table is captured too, but only defensively: the game keeps one
            // fixed list and refills it in place on a load, so its identity does
            // not change there. A load is caught by the save and player checks.
            MainGame game = MainGame.me;
            GameSave save = game?.save;
            WorldGameObject player = game?.player;
            Item playerData = player?.data;
            var worldObjects = WorldMap.objs;
            if (playerData == null)
                return;

            bool IsStillCurrent()
            {
                try
                {
                    return ReferenceEquals(OnlineCoopManager.Instance, coop) &&
                        coop.IsOnlineCoopEnabled &&
                        ReferenceEquals(MainGame.me, game) &&
                        ReferenceEquals(MainGame.me?.save, save) &&
                        ReferenceEquals(MainGame.me?.player, player) &&
                        ReferenceEquals(player?.data, playerData) &&
                        ReferenceEquals(WorldMap.objs, worldObjects) &&
                        (isCurrent == null || isCurrent());
                }
                catch (Exception)
                {
                    return false;
                }
            }

            StoryCatalogTaskMilestone[] milestones =
                StoryCatalogRuntime.GetTaskMilestones();
            string resolvedNpcId =
                StoryCatalogRuntime.ResolveKnownNpcId(npcId);
            for (int i = 0; i < milestones.Length; i++)
            {
                StoryCatalogTaskMilestone milestone = milestones[i];
                // The task id first: it rules out almost every milestone without
                // the alias lookup below (a game data read per milestone).
                if (!string.Equals(milestone.taskId, taskId, StringComparison.Ordinal))
                    continue;
                string resolvedMilestoneNpcId =
                    StoryCatalogRuntime.ResolveKnownNpcId(milestone.npcId);
                if (!string.Equals(
                        resolvedMilestoneNpcId,
                        resolvedNpcId,
                        StringComparison.Ordinal) ||
                    !StoryCatalogRuntime.IsTaskMilestoneActive(milestone, state))
                {
                    continue;
                }

                // Every write group below is preceded by this check, which also
                // covers whatever the previous group and the catalogue lookups
                // above ran. A pass that stops writes nothing after the change.
                // It leaves this milestone's receipts unwritten, so a later
                // reconcile in the current world can still deliver the grants.
                // In a typed campaign that reconcile gives the full count; in a
                // legacy save it tops up only to the catch-up amount (the player
                // then holds at least the grant's count). A live transition
                // stopped here never reaches the campaign ledger, and a remote
                // TaskState event stopped here leaves the native task state
                // unwritten.
                if (!IsStillCurrent())
                {
                    LogMilestonePassStopped(milestone);
                    return;
                }

                // The local SetTaskState prefix runs before the vanilla graph's
                // remaining nodes. In receipt-only mode, let that graph finish
                // its durable effects so an additive reward is not applied twice.
                if (!recordPersonalReceiptsOnly)
                {
                    QuestSideEffectSync.ApplyTaskMilestoneDurableEffects(milestone);

                    StoryCatalogWgoParamRepair[] wgoMinimums =
                        milestone.wgoParamMinimums ??
                        new StoryCatalogWgoParamRepair[0];
                    for (int j = 0; j < wgoMinimums.Length; j++)
                    {
                        StoryCatalogWgoParamRepair minimum = wgoMinimums[j];
                        WorldGameObject target = WorldMap.GetWorldGameObjectByObjId(
                            minimum.objectId,
                            true);
                        if (target?.data == null)
                            continue;

                        float current = target.GetParam(minimum.key, 0f);
                        if (current >= minimum.value)
                            continue;

                        if (!IsStillCurrent())
                        {
                            LogMilestonePassStopped(milestone);
                            return;
                        }

                        target.SetParam(minimum.key, minimum.value);
                        CoopMod.Logger.LogInfo(
                            $"[QuestSync] Applied catalogued task milestone " +
                            $"'{milestone.milestoneId}' to '{minimum.objectId}': " +
                            $"{minimum.key} {current:F0} -> {minimum.value:F0}");
                    }
                }

                if (!IsStillCurrent())
                {
                    LogMilestonePassStopped(milestone);
                    return;
                }

                QuestSideEffectSync.ApplyTaskMilestonePersonalItemGrants(
                    milestone,
                    liveTransition,
                    recordPersonalReceiptsOnly,
                    IsStillCurrent);
            }
        }

        private static void LogMilestonePassStopped(StoryCatalogTaskMilestone milestone)
        {
            CoopMod.Logger.LogWarning(
                "[QuestSync] Task milestone pass stopped before milestone '" +
                milestone?.milestoneId + "': the session, save, player, player " +
                "data or event continuation it started on is no longer current");
        }

        internal static void ReconcileCurrentTaskMilestones()
        {
            KnownNPCList knownNpcs = MainGame.me?.save?.known_npcs;
            if (knownNpcs == null)
                return;

            StoryCatalogTaskMilestone[] milestones =
                StoryCatalogRuntime.GetTaskMilestones();
            var reconciledTasks = new HashSet<string>(StringComparer.Ordinal);
            // One session check for the reconcile walk; a refused milestone grant is
            // not receipted, so the next session-enable reconcile delivers it.
            Func<bool> sessionCurrent = QuestSideEffectSync.CaptureCurrentSessionCheck();
            for (int i = 0; i < milestones.Length; i++)
            {
                // Each pass below runs game callbacks. If one replaced the save's
                // NPC list, the rest of this walk would read task states from the
                // old list and apply them to the new world; the next reconcile
                // starts again from the current one.
                if (!ReferenceEquals(MainGame.me?.save?.known_npcs, knownNpcs))
                    return;

                StoryCatalogTaskMilestone milestone = milestones[i];
                string taskKey = milestone.npcId + "\n" + milestone.taskId;
                if (!reconciledTasks.Add(taskKey))
                    continue;

                string knownNpcId =
                    StoryCatalogRuntime.ResolveKnownNpcId(milestone.npcId);
                KnownNPC npc = knownNpcs.GetNPC(knownNpcId);
                if (npc == null)
                    continue;

                ApplyTaskMilestones(
                    knownNpcId,
                    milestone.taskId,
                    npc.GetQuestState(milestone.taskId),
                    sessionCurrent);
            }
        }


        // Subtype 1 is the host's announcement of a task state it has committed or set natively. A member asks for
        // a task on the host command route instead (TryRequestTaskState), so only the host sends it.
        internal void SendTaskStateEvent(string npcId, string taskId, int state)
        {
            if (IsHost) SendQuestEvent(SubTaskState, npcId, taskId, state);
        }

        internal void SendMetNpcEvent(string npcId) => SendQuestEvent(SubMetNpc, npcId);

        internal void SendRemoveNpcEvent(string npcId) => SendQuestEvent(SubRemoveNpc, npcId);

        // Subtypes 4 and 5 are the host's announcements of a committed start or end. Only the host sends
        // them; a member asks for a start or an end on the host command route instead.
        internal void SendQuestStartEvent(string questId)
        {
            if (IsHost) SendQuestEvent(SubQuestStart, questId);
        }

        internal void SendQuestEndEvent(string questId, bool succeeded)
        {
            if (IsHost) SendQuestEvent(SubQuestEnd, questId, succeeded: succeeded);
        }

        protected override void BroadcastPayload(byte[] payload)
        {
            BroadcastPreparedQuestSnapshot(payload);
        }

        private static List<string> GetSucceededQuests(QuestSystem qs)
        {
            var field = typeof(QuestSystem).GetField("_succed_quests",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            return field?.GetValue(qs) as List<string> ?? new List<string>();
        }

        private static List<string> GetFailedQuests(QuestSystem qs)
        {
            var field = typeof(QuestSystem).GetField("_failed_quests",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            return field?.GetValue(qs) as List<string> ?? new List<string>();
        }

        private static List<string> GetExecutedQuests(QuestSystem qs)
        {
            var field = typeof(QuestSystem).GetField("_executed_quests",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            return field?.GetValue(qs) as List<string> ?? new List<string>();
        }

        private void OnQuestSyncReceived(CSteamID senderID, byte[] payload)
        {
            if (handlingFullSnapshot || capturingFullSnapshot || dispatchingFullSnapshot ||
                handlingQuestEvent || dispatchingQuestEvent || !IsStateReceiverReady ||
                !QuestMessageCodec.TryDecode(payload, out var message)) return;
            // The sender is compared with the envelope the transport bound to the
            // session before the body is used: the actor is the sender, and a full
            // snapshot is the session host's alone (S13i; the transport checks the
            // same against the live session again).
            if (!IsSenderBoundToQuestEnvelope(senderID, message)) return;
            if (message.Subtype == SubFullSync) HandleFullSnapshot(message, senderID);
            else HandleQuestEvent(message, senderID);
        }

        // The full snapshot (subtype 0) is host-canonical in the ownership policy,
        // so only the host it names may author it. The peer-broadcast subtypes
        // keep the actor binding alone, as they always have.
        private static bool IsSenderBoundToQuestEnvelope(CSteamID sender, QuestMessage message) =>
            sender != CSteamID.Nil && message != null && message.ActorSteamId == sender.m_SteamID &&
            (message.Subtype != SubFullSync ||
             OpcodeOwnershipPolicy.CanApplyHostCanonical(Op.QuestSync, message.Subtype, message.HostSteamId == sender.m_SteamID));

        private static bool TryCaptureTaskStates(
            KnownNPCList knownNpcs,
            out Dictionary<string, List<KnownNPC.TaskState>> result)
        {
            result = new Dictionary<string, List<KnownNPC.TaskState>>(
                StringComparer.Ordinal);
            if (knownNpcs?.npcs == null)
                return QuestMessageCodec.EnsureWireFieldCoverage();

            for (int i = 0; i < knownNpcs.npcs.Count; i++)
            {
                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                KnownNPC npc = knownNpcs.npcs[i];
                string npcId = StoryCatalogRuntime.ResolveKnownNpcId(npc?.npc_id);
                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                if (npc == null || string.IsNullOrEmpty(npcId) || npc.tasks == null)
                    continue;

                if (!result.TryGetValue(
                        npcId,
                        out List<KnownNPC.TaskState> captured))
                {
                    captured = new List<KnownNPC.TaskState>();
                    result.Add(npcId, captured);
                }

                if (!MergeTaskList(captured, npc.tasks, QuestMessageCodec.EnsureWireFieldCoverage)) return false;
            }
            return QuestMessageCodec.EnsureWireFieldCoverage();
        }

        private static bool TryMergeTaskStates(
            KnownNPCList knownNpcs,
            Dictionary<string, List<KnownNPC.TaskState>> previousTaskStates)
        {
            if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
            if (knownNpcs?.npcs == null || previousTaskStates == null)
                return QuestMessageCodec.EnsureWireFieldCoverage();

            var incomingNpcIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < knownNpcs.npcs.Count; i++)
            {
                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                KnownNPC npc = knownNpcs.npcs[i];
                string npcId = StoryCatalogRuntime.ResolveKnownNpcId(npc?.npc_id);
                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                if (npc == null || string.IsNullOrEmpty(npcId) || npc.tasks == null)
                    continue;

                incomingNpcIds.Add(npcId);
                var merged = new List<KnownNPC.TaskState>();
                if (!MergeTaskList(merged, npc.tasks, QuestMessageCodec.EnsureWireFieldCoverage)) return false;
                if (previousTaskStates.TryGetValue(
                        npcId,
                        out List<KnownNPC.TaskState> previous))
                {
                    // Preserve task progress only for NPCs present in the incoming
                    // snapshot. This closes crossed-event races without recreating
                    // an NPC that a later story action intentionally removed.
                    if (!MergeTaskList(merged, previous, QuestMessageCodec.EnsureWireFieldCoverage)) return false;
                }

                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                npc.tasks.Clear();
                npc.tasks.AddRange(merged);
            }

            // A task event can cross an older host snapshot in the opposite
            // direction. Preserve an omitted NPC only when it owns a catalogued
            // story milestone; all other omissions remain authoritative so a
            // deliberate RemoveNPC action is not undone.
            if (!TryGetCataloguedTaskKeys(out HashSet<string> cataloguedTasks)) return false;
            foreach (KeyValuePair<string, List<KnownNPC.TaskState>> previous in
                     previousTaskStates)
            {
                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                if (incomingNpcIds.Contains(previous.Key))
                    continue;

                // An NPC a story script removed from the journal is never restored from a stale local copy
                // (decision C13), even when a catalogued milestone still names one of its tasks.
                if (StoryRemovalGuard.IsGuardedNpc(previous.Key))
                {
                    CoopMod.Logger.LogInfo(
                        $"[QuestSync] Not restoring story-removed NPC '{previous.Key}' " +
                        "omitted from a full snapshot");
                    continue;
                }

                var preserved = new List<KnownNPC.TaskState>();
                for (int i = 0; i < previous.Value.Count; i++)
                {
                    KnownNPC.TaskState task = previous.Value[i];
                    if (task != null && cataloguedTasks.Contains(
                            GetTaskKey(previous.Key, task.id)))
                    {
                        if (!MergeTaskList(
                            preserved,
                            new List<KnownNPC.TaskState> { task },
                            QuestMessageCodec.EnsureWireFieldCoverage)) return false;
                    }
                }

                if (preserved.Count == 0)
                    continue;

                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                var restoredNpc = new KnownNPC();
                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                restoredNpc.npc_id = previous.Key;
                restoredNpc.tasks.AddRange(preserved);
                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                knownNpcs.npcs.Add(restoredNpc);
                CoopMod.Logger.LogWarning(
                    $"[QuestSync] Preserved {preserved.Count} catalogued task " +
                    $"state(s) for omitted NPC '{previous.Key}' across a stale " +
                    "full snapshot");
                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
            }
            return QuestMessageCodec.EnsureWireFieldCoverage();
        }

        private static bool TryGetCataloguedTaskKeys(out HashSet<string> result)
        {
            result = new HashSet<string>(StringComparer.Ordinal);
            if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
            StoryCatalogTaskMilestone[] milestones =
                StoryCatalogRuntime.GetTaskMilestones();
            if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
            for (int i = 0; i < milestones.Length; i++)
            {
                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                StoryCatalogTaskMilestone milestone = milestones[i];
                string npcId = StoryCatalogRuntime.ResolveKnownNpcId(milestone.npcId);
                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                result.Add(GetTaskKey(npcId, milestone.taskId));
            }
            return QuestMessageCodec.EnsureWireFieldCoverage();
        }

        private static string GetTaskKey(string npcId, string taskId) =>
            (npcId ?? string.Empty) + "\n" + (taskId ?? string.Empty);

        private static bool MergeTaskList(
            List<KnownNPC.TaskState> destination,
            List<KnownNPC.TaskState> source,
            Func<bool> isSchemaCurrent)
        {
            for (int i = 0; i < source.Count; i++)
            {
                if (isSchemaCurrent != null && !isSchemaCurrent()) return false;
                KnownNPC.TaskState candidate = source[i];
                if (candidate == null || string.IsNullOrEmpty(candidate.id) ||
                    candidate.state == KnownNPC.TaskState.State.Unknown)
                {
                    continue;
                }

                KnownNPC.TaskState existing = null;
                for (int j = 0; j < destination.Count; j++)
                {
                    if (string.Equals(
                            destination[j].id,
                            candidate.id,
                            StringComparison.Ordinal))
                    {
                        existing = destination[j];
                        break;
                    }
                }

                if (existing == null)
                {
                    var copied = new KnownNPC.TaskState();
                    if (isSchemaCurrent != null && !isSchemaCurrent()) return false;
                    copied.id = candidate.id;
                    copied.state = candidate.state;
                    if (isSchemaCurrent != null && !isSchemaCurrent()) return false;
                    destination.Add(copied);
                }
                else if (candidate.state == KnownNPC.TaskState.State.Complete)
                {
                    if (isSchemaCurrent != null && !isSchemaCurrent()) return false;
                    existing.state = KnownNPC.TaskState.State.Complete;
                    if (isSchemaCurrent != null && !isSchemaCurrent()) return false;
                }
            }
            return isSchemaCurrent == null || isSchemaCurrent();
        }

        private static void MergeTerminalQuestStates(
            QuestSystem quests,
            HashSet<string> previouslySucceeded,
            HashSet<string> previouslyFailed)
        {
            if (quests == null)
                return;

            List<string> succeeded = GetSucceededQuests(quests);
            List<string> failed = GetFailedQuests(quests);
            HashSet<string> succeededSet = DeduplicateTerminalList(succeeded);
            HashSet<string> failedSet = DeduplicateTerminalList(failed);

            // Host snapshots and quest-end events from other players have independent
            // origin sequences. Preserve a terminal state already observed locally when an
            // older host snapshot crosses the completion event in flight.
            foreach (string questId in previouslySucceeded)
            {
                if (succeededSet.Add(questId))
                    succeeded.Add(questId);
            }

            foreach (string questId in previouslyFailed)
            {
                if (failedSet.Add(questId))
                    failed.Add(questId);
            }

            // A malformed or concurrently completed snapshot must not leave a quest
            // in both terminal lists. Success wins globally so every peer resolves
            // the same payload identically, regardless of its local history.
            for (int i = failed.Count - 1; i >= 0; i--)
            {
                string questId = failed[i];
                if (!succeededSet.Contains(questId))
                    continue;

                failed.RemoveAt(i);
                failedSet.Remove(questId);
                CoopMod.Logger.LogWarning(
                    $"[QuestSync] Resolved conflicting terminal quest state as " +
                    $"succeeded: quest={questId}");
            }
        }

        private static HashSet<string> DeduplicateTerminalList(List<string> list)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < list.Count;)
            {
                if (string.IsNullOrEmpty(list[i]) || !seen.Add(list[i]))
                    list.RemoveAt(i);
                else
                    i++;
            }
            return seen;
        }

        private void HandleTaskState(QuestEvent incoming, CSteamID senderID,
            QuestEventContinuation continuation)
        {
            if (incoming == null || incoming.Subtype != SubTaskState || !continuation.IsCurrent()) return;
            string npcId = incoming.Id, taskId = incoming.TaskId;
            var state = (KnownNPC.TaskState.State)incoming.TaskState;
            KnownNPCList knownNpcs = continuation.Target.Npcs;
            GameSave save = continuation.Target.Save;
            if (knownNpcs == null || save == null || !ReferenceEquals(save.known_npcs, knownNpcs) ||
                !continuation.IsCurrent() || !NativeQuestRecordBoundary.TryValidateKnownNpcs(knownNpcs, out _)) return;

            KnownNPC npc = null;
            List<KnownNPC.TaskState> npcTasks = null;
            ApplyRemote(() =>
            {
                if (!continuation.IsCurrent() ||
                    !NativeQuestRecordBoundary.TryValidateKnownNpcs(knownNpcs, out _)) return;
                KnownNPC priorNpc = continuation.Target.FindNpc(npcId);
                List<KnownNPC.TaskState> priorTasks = priorNpc?.tasks;
                npc = knownNpcs.GetOrCreateNPC(npcId);
                if (!continuation.IsCurrentAfterCallback() || !continuation.Target.ContainsNpc(npc, npcId) ||
                    (priorNpc != null && (!ReferenceEquals(npc, priorNpc) || !ReferenceEquals(npc.tasks, priorTasks))) ||
                    npc == null || npc.tasks == null) return;
                npcTasks = npc.tasks;
                KnownNPC.TaskState.State current = npc.GetQuestState(taskId);
                if (!continuation.IsCurrentAfterCallback() || !continuation.Target.ContainsNpc(npc, npcId, npcTasks)) return;
                if (GetTaskStateRank(current) > GetTaskStateRank(state))
                {
                    if (!continuation.IsCurrent() || !continuation.Target.ContainsNpc(npc, npcId, npcTasks)) return;
                    ApplyTaskMilestones(npcId, taskId, current, continuation.IsCurrentAfterCallback,
                        liveTransition: true);
                    if (!continuation.IsCurrentAfterCallback() || !continuation.Target.ContainsNpc(npc, npcId, npcTasks)) return;
                    if (!continuation.IsCurrent()) return;
                    CoopMod.Logger.LogWarning(
                        $"{LogPrefix} Ignored regressive TaskState: npc={npcId}, task={taskId}, current={current}, incoming={state}");
                    if (!continuation.IsCurrentAfterCallback()) return;
                    return;
                }

                // A held state this game never showed through the native set (a quest snapshot or a catalog
                // minimum carried it here silently before the host's own native set announced it) still gets the
                // game's presentation once, such as the "task complete" popup. Nothing is written and no milestone
                // pass runs: the native set only redraws and re-stores the state it already holds.
                if (current == state && IsPresentableTaskState(state) &&
                    !WasTaskStatePresented(save, npcId, taskId, state))
                {
                    try
                    {
                        if (!continuation.IsCurrent() || !continuation.Target.ContainsNpc(npc, npcId, npcTasks)) return;
                        save.SetTaskState(npcId, taskId, state, null);
                        if (!continuation.IsCurrentAfterCallback()) return;
                        CoopMod.Logger.LogInfo(
                            $"{LogPrefix} Showed the task presentation for a state that arrived silently: npc={npcId}, task={taskId}, state={state}");
                    }
                    catch (Exception ex)
                    {
                        if (!continuation.IsCurrent()) return;
                        CoopMod.Logger.LogWarning(
                            $"{LogPrefix} Could not show the task presentation for a held state: {ex.Message}");
                    }
                    return;
                }

                // The state is already held: a repeat changes nothing and runs no milestone pass. This is the
                // announcement of the member's own request, whose local set already ran the pass.
                if (current == state) return;

                if (!continuation.IsCurrent() || !continuation.Target.ContainsNpc(npc, npcId, npcTasks)) return;
                ApplyTaskMilestones(npcId, taskId, state, continuation.IsCurrentAfterCallback,
                    liveTransition: true);
                if (!continuation.IsCurrentAfterCallback() || !continuation.Target.ContainsNpc(npc, npcId, npcTasks)) return;

                // These legacy native calls remain one-shot. Revalidate the
                // captured NPC row after each callback before a later write.
                if (!continuation.IsCurrent() || !continuation.Target.ContainsNpc(npc, npcId, npcTasks) ||
                    npcTasks == null) return;
                npc.SetQuestState(taskId, state);
                if (!continuation.IsCurrentAfterCallback() || !continuation.Target.ContainsNpc(npc, npcId, npcTasks)) return;
                try
                {
                    if (!continuation.IsCurrent() || !continuation.Target.ContainsNpc(npc, npcId, npcTasks)) return;
                    save.SetTaskState(npcId, taskId, state, null);
                    if (!continuation.IsCurrentAfterCallback() || !continuation.Target.ContainsNpc(npc, npcId, npcTasks)) return;
                }
                catch (Exception ex)
                {
                    if (!continuation.IsCurrent()) return;
                    CoopMod.Logger.LogWarning(
                        $"{LogPrefix} Applied TaskState but could not show its vanilla presentation: {ex.Message}");
                    if (!continuation.IsCurrentAfterCallback()) return;
                }
            });
            if (!continuation.IsCurrentAfterCallback() || !continuation.Target.ContainsNpc(npc, npcId, npcTasks)) return;
            CoopMod.Logger.LogInfo($"{LogPrefix} Applied TaskState: npc={npcId}, task={taskId}, state={state}");
            if (!continuation.IsCurrentAfterCallback()) return;
        }

        // Task states the native set ran for on this game, for the save it ran on. The SetTaskState prefix notes
        // each one; a host announcement of a held state is a plain repeat only when it is noted here.
        private static readonly HashSet<string> presentedTaskStates = new HashSet<string>(StringComparer.Ordinal);
        private static GameSave presentedTaskStatesSave;

        private static string PresentedTaskStateKey(string npcId, string taskId, KnownNPC.TaskState.State state) =>
            (npcId ?? string.Empty) + "\u001f" + (taskId ?? string.Empty) + "\u001f" + (int)state;

        internal static void NoteTaskStatePresented(GameSave save, string npcId, string taskId,
            KnownNPC.TaskState.State state)
        {
            if (save == null || string.IsNullOrEmpty(taskId)) return;
            if (!ReferenceEquals(save, presentedTaskStatesSave))
            {
                presentedTaskStates.Clear();
                presentedTaskStatesSave = save;
            }
            presentedTaskStates.Add(PresentedTaskStateKey(npcId, taskId, state));
        }

        private static bool WasTaskStatePresented(GameSave save, string npcId, string taskId,
            KnownNPC.TaskState.State state) =>
            save != null && ReferenceEquals(save, presentedTaskStatesSave) &&
            presentedTaskStates.Contains(PresentedTaskStateKey(npcId, taskId, state));

        private static bool IsPresentableTaskState(KnownNPC.TaskState.State state) =>
            state == KnownNPC.TaskState.State.Visible || state == KnownNPC.TaskState.State.Complete;

        private static int GetTaskStateRank(KnownNPC.TaskState.State state)
        {
            if (state == KnownNPC.TaskState.State.Complete)
                return 2;
            if (state == KnownNPC.TaskState.State.Visible)
                return 1;
            return 0;
        }

        private void HandleMetNpc(QuestEvent incoming, CSteamID senderID,
            QuestEventContinuation continuation)
        {
            if (incoming == null || incoming.Subtype != SubMetNpc || !continuation.IsCurrent()) return;
            string npcId = incoming.Id;
            KnownNPCList knownNpcs = continuation.Target.Npcs;
            if (knownNpcs == null || !NativeQuestRecordBoundary.TryValidateKnownNpcs(knownNpcs, out _)) return;
            KnownNPC npc = null;
            ApplyRemote(() =>
            {
                if (!continuation.IsCurrent() || !NativeQuestRecordBoundary.TryValidateKnownNpcs(knownNpcs, out _)) return;
                npc = knownNpcs.GetOrCreateNPC(npcId);
                if (!continuation.IsCurrentAfterCallback() || !continuation.Target.ContainsNpc(npc, npcId)) return;
            });
            if (!continuation.IsCurrentAfterCallback() || !continuation.Target.ContainsNpc(npc, npcId)) return;
            CoopMod.Logger.LogInfo($"{LogPrefix} Applied MetNpc: npc={npcId}");
            if (!continuation.IsCurrentAfterCallback()) return;
        }

        private void HandleRemoveNpc(QuestEvent incoming, CSteamID senderID,
            QuestEventContinuation continuation)
        {
            if (incoming == null || incoming.Subtype != SubRemoveNpc || !continuation.IsCurrent()) return;
            string npcId = incoming.Id;
            KnownNPCList knownNpcs = continuation.Target.Npcs;
            if (knownNpcs == null || !NativeQuestRecordBoundary.TryValidateKnownNpcs(knownNpcs, out _)) return;
            ApplyRemote(() =>
            {
                if (!continuation.IsCurrent() || !NativeQuestRecordBoundary.TryValidateKnownNpcs(knownNpcs, out _)) return;
                knownNpcs.RemoveNPC(npcId);
                if (!continuation.IsCurrentAfterCallback()) return;
            });
            if (!continuation.IsCurrentAfterCallback()) return;
            CoopMod.Logger.LogInfo($"{LogPrefix} Applied RemoveNpc: npc={npcId}");
            if (!continuation.IsCurrentAfterCallback()) return;
        }

        private void HandleQuestStart(QuestEvent incoming, CSteamID senderID,
            QuestEventContinuation continuation)
        {
            if (incoming == null || incoming.Subtype != SubQuestStart || !continuation.IsCurrent()) return;
            string questId = incoming.Id;
            bool durableOnly = StoryCatalogRuntime.ShouldApplyRemoteQuestAsDurableStateOnly(questId);
            if (!continuation.IsCurrentAfterCallback()) return;
            if (!durableOnly)
            {
                CoopMod.Logger.LogError($"{LogPrefix} Rejected unsupported observer application for QuestStart: quest={questId}");
                if (!continuation.IsCurrentAfterCallback()) return;
                return;
            }

            QuestDefinition questDef = continuation.Target.FindQuestDefinition(questId);
            if (!continuation.IsCurrent() || (questDef != null && !continuation.IsDefinitionCurrent(questId, questDef))) return;
            QuestSystem quests = continuation.Target.Quests;
            if (!NativeQuestRecordBoundary.TryValidateQuests(quests, out _)) return;
            if (questDef != null && quests != null)
            {
                bool succeeded = quests.IsQuestSucced(questId);
                if (!continuation.IsCurrentAfterCallback() || !continuation.IsDefinitionCurrent(questId, questDef)) return;
                bool failed = quests.IsQuestFaild(questId);
                if (!continuation.IsCurrentAfterCallback() || !continuation.IsDefinitionCurrent(questId, questDef)) return;
                if (succeeded || failed)
                {
                    CoopMod.Logger.LogWarning($"{LogPrefix} Rejected QuestStart for terminal quest: quest={questId}");
                    if (!continuation.IsCurrentAfterCallback()) return;
                    return;
                }
            }

            if (!continuation.IsCurrentAfterCallback()) return;
            CutsceneSyncPatches.MarkRemoteFirstBurialCutsceneHandoff(questId);
            if (!continuation.IsCurrentAfterCallback() || (questDef != null && !continuation.IsDefinitionCurrent(questId, questDef))) return;
            StoryCatalogRuntime.ObserveQuestStarted(questDef, remote: true);
            if (!continuation.IsCurrentAfterCallback() || (questDef != null && !continuation.IsDefinitionCurrent(questId, questDef))) return;

            if (questDef == null || quests == null) return;
            if (!continuation.Target.TryGetQuestLists(out List<QuestState> activeQuests,
                out _, out _, out List<string> executedQuests)) return;
            bool alreadyActive = continuation.Target.ContainsDefinition(activeQuests, questDef);
            if (!continuation.IsCurrent() || !continuation.IsDefinitionCurrent(questId, questDef)) return;
            if (alreadyActive)
            {
                ApplyRemote(() =>
                {
                    if (!continuation.IsCurrent() || !continuation.IsDefinitionCurrent(questId, questDef)) return;
                    QuestSideEffectSync.OnRemoteQuestStarted(questId);
                    if (!continuation.IsCurrentAfterCallback()) return;
                });
                if (!continuation.IsCurrentAfterCallback()) return;
                CoopMod.Logger.LogInfo($"{LogPrefix} Skipped QuestStart: quest={questId} (already active locally)");
                if (!continuation.IsCurrentAfterCallback()) return;
                return;
            }

            bool startStateApplied = false;
            ApplyRemote(() =>
            {
                if (!continuation.IsCurrent() || !continuation.IsDefinitionCurrent(questId, questDef)) return;
                startStateApplied = ApplyRemoteQuestStartState(
                    quests, questId, questDef, activeQuests, executedQuests, continuation);
                if (!startStateApplied) return;
                if (!continuation.IsCurrent() || !continuation.IsDefinitionCurrent(questId, questDef)) return;
                QuestSideEffectSync.OnRemoteQuestStarted(questId);
                if (!continuation.IsCurrentAfterCallback()) return;
            });
            if (!startStateApplied || !continuation.IsCurrentAfterCallback()) return;
            CoopMod.Logger.LogInfo($"{LogPrefix} Applied QuestStart: quest={questId}");
            if (!continuation.IsCurrentAfterCallback()) return;
        }

        private static bool ApplyRemoteQuestStartState(QuestSystem quests, string questId,
            QuestDefinition questDef,
            List<QuestState> currentQuests, List<string> executedQuests,
            QuestEventContinuation continuation)
        {
            if (quests == null || string.IsNullOrEmpty(questId) || questDef == null ||
                currentQuests == null || executedQuests == null ||
                !continuation.IsCurrent() || !continuation.IsDefinitionCurrent(questId, questDef) ||
                !continuation.Target.TryGetQuestLists(out List<QuestState> current,
                    out _, out _, out List<string> executed) || !ReferenceEquals(current, currentQuests) ||
                !ReferenceEquals(executed, executedQuests) ||
                !NativeQuestRecordBoundary.TryValidateQuests(quests, out _)) return false;
            bool succeeded = quests.IsQuestSucced(questId);
            if (!continuation.IsCurrentAfterCallback() || !continuation.IsDefinitionCurrent(questId, questDef)) return false;
            bool failed = quests.IsQuestFaild(questId);
            if (!continuation.IsCurrentAfterCallback() || !continuation.IsDefinitionCurrent(questId, questDef) || succeeded || failed) return false;
            if (continuation.Target.ContainsDefinition(currentQuests, questDef)) return false;

            if (!continuation.IsCurrent() || !continuation.IsDefinitionCurrent(questId, questDef) ||
                !continuation.Target.TryGetQuestLists(out current, out _, out _, out executed) ||
                !ReferenceEquals(current, currentQuests) || !ReferenceEquals(executed, executedQuests)) return false;
            var candidate = new QuestState();
            if (!continuation.IsCurrentAfterCallback() || !continuation.IsDefinitionCurrent(questId, questDef) ||
                !continuation.Target.TryGetQuestLists(out current, out _, out _, out executed) ||
                !ReferenceEquals(current, currentQuests) || !ReferenceEquals(executed, executedQuests)) return false;
            candidate.definition = questDef;
            candidate.state = QuestState.State.InProgress;
            if (!continuation.IsCurrent() || !continuation.IsDefinitionCurrent(questId, questDef) ||
                !continuation.Target.TryGetQuestLists(out current, out _, out _, out executed) ||
                !ReferenceEquals(current, currentQuests) || !ReferenceEquals(executed, executedQuests)) return false;
            currentQuests.Add(candidate);
            if (!continuation.IsCurrent() || !continuation.IsDefinitionCurrent(questId, questDef) ||
                !continuation.Target.ContainsQuestState(currentQuests, candidate, questDef, questId)) return false;

            // Native trigger setup may run callbacks. Stop before later list/UI
            // writes if it replaces the captured definition or session target.
            questDef.InitQuestEndTriggers();
            if (!continuation.IsCurrentAfterCallback() || !continuation.IsDefinitionCurrent(questId, questDef) ||
                !continuation.Target.ContainsQuestState(currentQuests, candidate, questDef, questId)) return false;
            if (!executedQuests.Contains(questId))
            {
                if (!continuation.IsCurrent() || !continuation.IsDefinitionCurrent(questId, questDef) ||
                    !continuation.Target.TryGetQuestLists(out current, out _, out _, out executed) ||
                    !ReferenceEquals(executed, executedQuests)) return false;
                executedQuests.Add(questId);
            }
            if (!continuation.IsCurrent() ||
                !continuation.Target.ContainsQuestState(currentQuests, candidate, questDef, questId)) return false;
            GUIElements.me?.quest_list?.Redraw();
            return continuation.IsCurrentAfterCallback() &&
                continuation.Target.ContainsQuestState(currentQuests, candidate, questDef, questId);
        }

        private void HandleQuestEnd(QuestEvent incoming, CSteamID senderID,
            QuestEventContinuation continuation)
        {
            if (incoming == null || incoming.Subtype != SubQuestEnd || !continuation.IsCurrent()) return;
            string questId = incoming.Id;
            bool succeeded = incoming.Succeeded;
            bool durableOnly = StoryCatalogRuntime.ShouldApplyRemoteQuestAsDurableStateOnly(questId);
            if (!continuation.IsCurrentAfterCallback()) return;
            if (!durableOnly)
            {
                CoopMod.Logger.LogError($"{LogPrefix} Rejected unsupported observer application for QuestEnd: quest={questId}");
                if (!continuation.IsCurrentAfterCallback()) return;
                return;
            }
            QuestDefinition questDef = continuation.Target.FindQuestDefinition(questId);
            if (!continuation.IsCurrent() || (questDef != null && !continuation.IsDefinitionCurrent(questId, questDef))) return;
            StoryCatalogRuntime.ObserveQuestEnded(questDef, succeeded, remote: true);
            if (!continuation.IsCurrentAfterCallback() || (questDef != null && !continuation.IsDefinitionCurrent(questId, questDef))) return;

            QuestSystem quests = continuation.Target.Quests;
            if (quests == null || !continuation.Target.TryGetQuestLists(out List<QuestState> activeQuests,
                out List<string> succeededQuests, out List<string> failedQuests, out _)) return;
            if (succeeded)
            {
                ApplyRemote(() =>
                {
                    if (!continuation.IsCurrent() || (questDef != null && !continuation.IsDefinitionCurrent(questId, questDef))) return;
                    QuestSideEffectSync.OnRemoteQuestSucceeded(questId);
                    if (!continuation.IsCurrentAfterCallback()) return;
                });
                if (!continuation.IsCurrent() || (questDef != null && !continuation.IsDefinitionCurrent(questId, questDef))) return;
            }

            bool alreadySucceeded = quests.IsQuestSucced(questId);
            if (!continuation.IsCurrentAfterCallback() || (questDef != null && !continuation.IsDefinitionCurrent(questId, questDef))) return;
            bool alreadyFailed = quests.IsQuestFaild(questId);
            if (!continuation.IsCurrentAfterCallback() || (questDef != null && !continuation.IsDefinitionCurrent(questId, questDef))) return;
            if ((succeeded && alreadySucceeded) || (!succeeded && alreadyFailed))
            {
                if (!NormalizeTerminalQuestStatesForEvent(quests, succeededQuests, failedQuests, continuation)) return;
                if (!continuation.IsCurrent()) return;
                CoopMod.Logger.LogInfo($"{LogPrefix} Skipped QuestEnd: quest={questId} (already completed locally)");
                if (!continuation.IsCurrentAfterCallback()) return;
                return;
            }
            if (!succeeded && alreadySucceeded)
            {
                if (!NormalizeTerminalQuestStatesForEvent(quests, succeededQuests, failedQuests, continuation)) return;
                if (!continuation.IsCurrent()) return;
                CoopMod.Logger.LogWarning($"{LogPrefix} Ignored conflicting failed QuestEnd because success already wins locally: quest={questId}");
                if (!continuation.IsCurrentAfterCallback()) return;
                return;
            }

            ApplyRemote(() => ApplyRemoteQuestEndState(quests, questId, succeeded,
                activeQuests, succeededQuests, failedQuests, continuation));
            if (!continuation.IsCurrent() || (questDef != null && !continuation.IsDefinitionCurrent(questId, questDef))) return;
            if (succeeded)
            {
                ApplyRemote(() =>
                {
                    if (!continuation.IsCurrent() || (questDef != null && !continuation.IsDefinitionCurrent(questId, questDef))) return;
                    QuestSideEffectSync.ReconcilePersonalRewardSourceAfterRemoteQuestState(questId);
                    if (!continuation.IsCurrentAfterCallback()) return;
                });
                if (!continuation.IsCurrent() || (questDef != null && !continuation.IsDefinitionCurrent(questId, questDef))) return;
            }
            CoopMod.Logger.LogInfo($"{LogPrefix} Applied QuestEnd: quest={questId}, succeeded={succeeded}");
            if (!continuation.IsCurrentAfterCallback()) return;
        }

        private static void ApplyRemoteQuestEndState(QuestSystem quests, string questId, bool succeeded,
            List<QuestState> currentQuests, List<string> succeededQuests,
            List<string> failedQuests, QuestEventContinuation continuation)
        {
            if (quests == null || string.IsNullOrEmpty(questId) || !continuation.IsCurrent() ||
                !continuation.Target.TryGetQuestLists(out List<QuestState> active,
                    out List<string> currentSucceeded, out List<string> currentFailed, out _) ||
                !ReferenceEquals(active, currentQuests) || !ReferenceEquals(currentSucceeded, succeededQuests) ||
                !ReferenceEquals(currentFailed, failedQuests) ||
                !NativeQuestRecordBoundary.TryValidateQuests(quests, out _)) return;
            for (int i = currentQuests.Count - 1; i >= 0; i--)
            {
                if (currentQuests[i]?.definition?.id == questId)
                {
                    if (!continuation.IsCurrent() ||
                        !continuation.Target.TryGetQuestLists(out active, out currentSucceeded, out currentFailed, out _) ||
                        !ReferenceEquals(active, currentQuests) || !ReferenceEquals(currentSucceeded, succeededQuests) ||
                        !ReferenceEquals(currentFailed, failedQuests)) return;
                    currentQuests.RemoveAt(i);
                }
            }
            List<string> completed = succeeded ? succeededQuests : failedQuests;
            if (!completed.Contains(questId))
            {
                if (!continuation.IsCurrent() ||
                    !continuation.Target.TryGetQuestLists(out active, out currentSucceeded, out currentFailed, out _) ||
                    !ReferenceEquals(active, currentQuests) || !ReferenceEquals(currentSucceeded, succeededQuests) ||
                    !ReferenceEquals(currentFailed, failedQuests)) return;
                completed.Add(questId);
            }
            if (!NormalizeTerminalQuestStatesForEvent(quests, succeededQuests, failedQuests, continuation)) return;

            // The initiating peer owns its live completion script. This observer
            // installs durable state only and leaves any earlier one-shot effects intact.
            if (!continuation.IsCurrent()) return;
            GUIElements.me?.quest_list?.Redraw();
            if (!continuation.IsCurrentAfterCallback()) return;
        }

        private static bool NormalizeTerminalQuestStatesForEvent(QuestSystem quests,
            List<string> succeeded, List<string> failed, QuestEventContinuation continuation)
        {
            if (quests == null || succeeded == null || failed == null || !continuation.IsCurrent() ||
                !continuation.Target.TryGetQuestLists(out _, out List<string> currentSucceeded,
                    out List<string> currentFailed, out _) || !ReferenceEquals(succeeded, currentSucceeded) ||
                !ReferenceEquals(failed, currentFailed) ||
                !NativeQuestRecordBoundary.TryValidateQuests(quests, out _)) return false;
            HashSet<string> succeededSet = DeduplicateTerminalListForEvent(succeeded, continuation);
            if (succeededSet == null) return false;
            HashSet<string> failedSet = DeduplicateTerminalListForEvent(failed, continuation);
            if (failedSet == null) return false;
            int conflicts = 0;
            for (int i = failed.Count - 1; i >= 0; i--)
            {
                string questId = failed[i];
                if (!succeededSet.Contains(questId)) continue;
                if (!continuation.IsCurrent() ||
                    !continuation.Target.TryGetQuestLists(out _, out currentSucceeded, out currentFailed, out _) ||
                    !ReferenceEquals(succeeded, currentSucceeded) || !ReferenceEquals(failed, currentFailed)) return false;
                failed.RemoveAt(i);
                failedSet.Remove(questId);
                if (!continuation.IsCurrent()) return false;
                conflicts++;
            }
            if (conflicts != 0)
            {
                // Defer the callback-capable logger until the list mutation loop
                // is complete. One nested admission then bounds the full native
                // shape traversal to one pass regardless of conflict count.
                CoopMod.Logger.LogWarning(
                    $"[QuestSync] Resolved {conflicts} conflicting terminal quest state(s) as succeeded.");
                if (!continuation.IsCurrentAfterCallback()) return false;
            }
            return continuation.IsCurrent();
        }

        private static HashSet<string> DeduplicateTerminalListForEvent(List<string> list,
            QuestEventContinuation continuation)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < list.Count;)
            {
                if (string.IsNullOrEmpty(list[index]) || !seen.Add(list[index]))
                {
                    if (!continuation.IsCurrent()) return null;
                    list.RemoveAt(index);
                }
                else index++;
            }
            return continuation.IsCurrent() ? seen : null;
        }

        private static void NormalizeTerminalQuestStates(QuestSystem quests)
        {
            MergeTerminalQuestStates(
                quests,
                new HashSet<string>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal));
        }

    }
}
