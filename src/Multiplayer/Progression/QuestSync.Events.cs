using System;
using System.Collections.Generic;
using System.Reflection;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;
using Steamworks;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class QuestSync
    {
        private bool dispatchingQuestEvent, handlingQuestEvent;

        // Pin the native owner before callback-capable session authorization.
        // This is an event-entry proof, not rollback of the legacy story/UI work.
        private sealed class QuestEventTarget
        {
            private const BindingFlags SavedFields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            private static readonly FieldInfo BalanceInstanceField = typeof(GameBalance).GetField("_instance",
                BindingFlags.Static | BindingFlags.NonPublic);
            private static readonly FieldInfo ActiveField = typeof(QuestSystem).GetField("_currnet_quests", SavedFields);
            private static readonly FieldInfo SucceededField = typeof(QuestSystem).GetField("_succed_quests", SavedFields);
            private static readonly FieldInfo FailedField = typeof(QuestSystem).GetField("_failed_quests", SavedFields);
            private static readonly FieldInfo ExecutedField = typeof(QuestSystem).GetField("_executed_quests", SavedFields);
            private static readonly FieldInfo ReadyField = typeof(QuestSystem).GetField("_quest_ready_to_start", SavedFields);
            private static readonly FieldInfo EndingField = typeof(QuestSystem).GetField("_ending_quests", SavedFields);
            private readonly MainGame game = MainGame.me;
            private readonly GameSave save = MainGame.me?.save;
            private readonly WorldGameObject player = MainGame.me?.player;
            private readonly object data = MainGame.me?.player?.data;
            private readonly object map = MainGame.me?.save?.map;
            private readonly object root = MainGame.me?.world_root;
            private readonly object logics = MainGame.me?.save?.game_logics;
            private readonly GameBalance balance = BalanceInstanceField?.GetValue(null) as GameBalance;
            private readonly object questDefinitions;
            private readonly KnownNPCList npcs = MainGame.me?.save?.known_npcs;
            private readonly QuestSystem quests = MainGame.me?.save?.quests;
            private readonly object npcList = MainGame.me?.save?.known_npcs?.npcs;
            private readonly object active, succeeded, failed, executed, ready, ending;

            internal QuestEventTarget()
            {
                questDefinitions = balance?.quests_data;
                if (quests == null) return;
                active = ActiveField?.GetValue(quests);
                succeeded = SucceededField?.GetValue(quests);
                failed = FailedField?.GetValue(quests);
                executed = ExecutedField?.GetValue(quests);
                ready = ReadyField?.GetValue(quests);
                ending = EndingField?.GetValue(quests);
            }

            private static bool Alive(object value) => !ReferenceEquals(value, null) &&
                (!(value is UnityEngine.Object native) || native != null);

            internal bool IsCurrent() => MainGame.game_started && Alive(game) && Alive(player) &&
                save != null && data != null && Alive(map) && Alive(root) && Alive(logics) &&
                balance != null && BalanceInstanceField != null &&
                ReferenceEquals(BalanceInstanceField.GetValue(null), balance) &&
                ReferenceEquals(balance.quests_data, questDefinitions) &&
                npcList != null && quests != null && active != null && succeeded != null && failed != null && executed != null && ready != null &&
                ActiveField != null && SucceededField != null && FailedField != null && ExecutedField != null &&
                ReferenceEquals(npcs?.npcs, npcList) && ReferenceEquals(ActiveField.GetValue(quests), active) &&
                ReferenceEquals(SucceededField.GetValue(quests), succeeded) && ReferenceEquals(FailedField.GetValue(quests), failed) &&
                ReferenceEquals(ExecutedField.GetValue(quests), executed) && ReadyField != null &&
                ReferenceEquals(ReadyField.GetValue(quests), ready) && EndingField != null &&
                ReferenceEquals(EndingField.GetValue(quests), ending) && ReferenceEquals(MainGame.me, game) &&
                ReferenceEquals(game.save, save) && ReferenceEquals(game.player, player) &&
                ReferenceEquals(player.data, data) && ReferenceEquals(save.map, map) &&
                ReferenceEquals(game.world_root, root) && ReferenceEquals(save.game_logics, logics) &&
                ReferenceEquals(save.known_npcs, npcs) && ReferenceEquals(save.quests, quests) &&
                npcList != null && questDefinitions != null;

            // Full bounded shape traversal is performed at event admission and
            // at callback boundaries that can replace native records. Ordinary
            // continuation checks below are intentionally O(1), not a repeated
            // scan of every active quest and NPC/task on every later write.
            internal bool IsNativeShapeCurrent() => IsCurrent() &&
                NativeQuestRecordBoundary.TryValidate(quests, npcs, out _);

            internal bool ContainsNpc(KnownNPC npc, string npcId)
            {
                if (!IsCurrent() || npc == null || npcId == null ||
                    !string.Equals(npc.npc_id, npcId, StringComparison.Ordinal) ||
                    !(npcList is System.Collections.Generic.List<KnownNPC> rows)) return false;
                for (int index = 0; index < rows.Count; index++)
                    if (ReferenceEquals(rows[index], npc)) return true;
                return false;
            }

            internal KnownNPC FindNpc(string npcId)
            {
                if (!IsCurrent() || string.IsNullOrEmpty(npcId) ||
                    !(npcList is System.Collections.Generic.List<KnownNPC> rows)) return null;
                for (int index = 0; index < rows.Count; index++)
                    if (string.Equals(rows[index]?.npc_id, npcId, StringComparison.Ordinal)) return rows[index];
                return null;
            }

            internal bool ContainsNpc(KnownNPC npc, string npcId,
                System.Collections.Generic.List<KnownNPC.TaskState> tasks) =>
                ContainsNpc(npc, npcId) && tasks != null && ReferenceEquals(npc.tasks, tasks);

            internal bool TryGetQuestLists(out System.Collections.Generic.List<QuestState> activeQuests,
                out System.Collections.Generic.List<string> succeededQuests,
                out System.Collections.Generic.List<string> failedQuests,
                out System.Collections.Generic.List<string> executedQuests)
            {
                activeQuests = active as System.Collections.Generic.List<QuestState>;
                succeededQuests = succeeded as System.Collections.Generic.List<string>;
                failedQuests = failed as System.Collections.Generic.List<string>;
                executedQuests = executed as System.Collections.Generic.List<string>;
                return IsCurrent() && activeQuests != null && succeededQuests != null &&
                    failedQuests != null && executedQuests != null;
            }

            internal bool ContainsDefinition(System.Collections.Generic.List<QuestState> activeQuests,
                QuestDefinition definition)
            {
                if (!IsCurrent() || !ReferenceEquals(activeQuests, active) || definition == null) return false;
                for (int index = 0; index < activeQuests.Count; index++)
                    if (ReferenceEquals(activeQuests[index]?.definition, definition)) return true;
                return false;
            }

            internal bool ContainsQuestState(System.Collections.Generic.List<QuestState> activeQuests,
                QuestState state, QuestDefinition definition, string questId)
            {
                if (!IsCurrent() || !ReferenceEquals(activeQuests, active) || state == null || definition == null ||
                    !string.Equals(definition.id, questId, StringComparison.Ordinal)) return false;
                bool found = false;
                for (int index = 0; index < activeQuests.Count; index++)
                {
                    QuestState candidate = activeQuests[index];
                    if (!ReferenceEquals(candidate, state)) continue;
                    if (found || !ReferenceEquals(candidate.definition, definition) ||
                        !string.Equals(candidate.definition.id, questId, StringComparison.Ordinal)) return false;
                    found = true;
                }
                return found;
            }

            internal bool ContainsNativeEndState(QuestSystem owner, QuestState state, bool queued, bool requireTail)
            {
                if (!IsNativeShapeCurrent() || !ReferenceEquals(owner, quests) || state?.definition == null)
                    return false;
                var rows = (queued ? ending : active) as System.Collections.Generic.List<QuestState>;
                if (rows == null) return false;
                int found = 0;
                for (int index = 0; index < rows.Count; index++)
                    if (ReferenceEquals(rows[index], state)) found++;
                if (found != 1 || (requireTail && (rows.Count == 0 || !ReferenceEquals(rows[rows.Count - 1], state))))
                    return false;
                return true;
            }

            /// <summary>
            /// Locates the quest an end request was made for across the native active and ending lists, by identity:
            /// this QuestSystem, exactly one row with the quest id, and the request's own catalog definition object.
            /// A host snapshot publishes a fresh QuestState object for every quest that stays active, so the row may be
            /// another object of the same quest: it is reported in <paramref name="current"/>, and the caller re-binds
            /// the request to it. A row of another definition object, more than one row, or a row in both lists is a
            /// replacement and is never treated as the request's quest. The ending tail and native busy flags let the
            /// caller defer a committed end until the ordinary queue can run it.
            /// </summary>
            internal bool TryLocateNativeEndState(QuestSystem owner, QuestState state, out QuestState current,
                out bool inActive, out bool inEnding, out bool endingTail, out bool replaced)
            {
                current = null;
                inActive = inEnding = endingTail = replaced = false;
                if (!IsNativeShapeCurrent() || !ReferenceEquals(owner, quests) || state?.definition == null ||
                    !(active is System.Collections.Generic.List<QuestState> activeRows) ||
                    !(ending is System.Collections.Generic.List<QuestState> endingRows))
                    return false;
                int sameIdCount = 0;
                for (int index = 0; index < activeRows.Count; index++)
                {
                    QuestState candidate = activeRows[index];
                    if (!string.Equals(candidate?.definition?.id, state.definition.id, StringComparison.Ordinal)) continue;
                    sameIdCount++;
                    current = candidate;
                    inActive = true;
                }
                for (int index = 0; index < endingRows.Count; index++)
                {
                    QuestState candidate = endingRows[index];
                    if (!string.Equals(candidate?.definition?.id, state.definition.id, StringComparison.Ordinal)) continue;
                    sameIdCount++;
                    current = candidate;
                    inEnding = true;
                }
                if (sameIdCount == 0) return IsCurrent();
                if (sameIdCount > 1 || (inActive && inEnding) || !ReferenceEquals(current.definition, state.definition))
                {
                    current = null;
                    inActive = inEnding = false;
                    replaced = true;
                    return false;
                }
                endingTail = inEnding && endingRows.Count > 0 && ReferenceEquals(endingRows[endingRows.Count - 1], current);
                return IsCurrent();
            }

            internal QuestDefinition FindQuestDefinition(string id)
            {
                if (!IsCurrent() || string.IsNullOrEmpty(id) ||
                    !(questDefinitions is System.Collections.Generic.List<QuestDefinition> definitions)) return null;
                for (int index = 0; index < definitions.Count; index++)
                {
                    QuestDefinition candidate = definitions[index];
                    if (candidate != null && string.Equals(candidate.id, id, StringComparison.Ordinal))
                        return candidate;
                }
                return null;
            }

            internal bool ContainsDefinitionInCatalog(string id, QuestDefinition definition)
            {
                if (!IsCurrent() || string.IsNullOrEmpty(id) || definition == null ||
                    !(questDefinitions is System.Collections.Generic.List<QuestDefinition> definitions)) return false;
                QuestDefinition match = null;
                for (int index = 0; index < definitions.Count; index++)
                {
                    QuestDefinition candidate = definitions[index];
                    if (candidate == null || !string.Equals(candidate.id, id, StringComparison.Ordinal)) continue;
                    if (match != null) return false;
                    match = candidate;
                }
                return ReferenceEquals(match, definition);
            }

            internal QuestSystem Quests => quests;
            internal GameSave Save => save;
            internal KnownNPCList Npcs => npcs;
        }

        private sealed class QuestEventContinuation
        {
            private readonly QuestSnapshotContext context;
            private readonly QuestEventTarget target;
            private bool rejected;

            internal QuestEventContinuation(QuestSnapshotContext context, QuestEventTarget target)
            {
                this.context = context;
                this.target = target;
            }

            internal QuestEventTarget Target => target;
            internal bool IsCurrent()
            {
                if (rejected) return false;
                bool current = QuestMessageCodec.EnsureWireFieldCoverage() &&
                    context != null && context.IsCurrent() && target != null && target.IsCurrent() &&
                    QuestMessageCodec.EnsureWireFieldCoverage();
                if (!current) rejected = true;
                return current;
            }

            // Use after callback-capable native/story/catalog/side-effect work,
            // not between plain identity checks and adjacent bounded writes.
            internal bool IsCurrentAfterCallback()
            {
                if (rejected) return false;
                bool current = QuestMessageCodec.EnsureWireFieldCoverage() &&
                    context != null && context.IsCurrent() && target != null && target.IsNativeShapeCurrent() &&
                    QuestMessageCodec.EnsureWireFieldCoverage();
                if (!current) rejected = true;
                return current;
            }

            internal bool IsDefinitionCurrent(string id, QuestDefinition definition)
            {
                if (!IsCurrent() || string.IsNullOrEmpty(id) || definition == null ||
                    !target.ContainsDefinitionInCatalog(id, definition) ||
                    !NativeQuestRecordBoundary.TryValidateDefinition(definition, out _))
                {
                    rejected = true;
                    return false;
                }
                bool current = IsCurrent() && target.ContainsDefinitionInCatalog(id, definition) &&
                    NativeQuestRecordBoundary.TryValidateDefinition(definition, out _);
                if (!current) rejected = true;
                return current;
            }
        }

        private void SendQuestEvent(byte subtype, string id, string taskId = null,
            int taskState = 0, bool succeeded = false)
        {
            if (!QuestMessageCodec.EnsureWireFieldCoverage() ||
                !IsStateReceiverReady || !IsOnline || IsApplyingRemoteChange || GlobalRemoteApplyActive ||
                handlingFullSnapshot || capturingFullSnapshot || dispatchingFullSnapshot ||
                handlingQuestEvent || dispatchingQuestEvent) return;
            dispatchingQuestEvent = true;
            try
            {
                var target = new QuestEventTarget();
                if (!target.IsNativeShapeCurrent() || !TryCaptureQuestContext(IsHost, out var context)) return;
                uint sequence = context.Sequences.NextSequence;
                if (!QuestEventCodec.TryEncode(subtype, sequence, id, taskId, taskState, succeeded, out var body) ||
                    !QuestMessageCodec.TryEncode(context.Session.LobbyId, context.Session.HostSteamId,
                        context.Session.Epoch, context.Session.LocalActorSteamId, body, out var envelope) ||
                    !QuestMessageCodec.EnsureWireFieldCoverage() || !context.IsCurrent(true) ||
                    !target.IsNativeShapeCurrent() || !QuestMessageCodec.EnsureWireFieldCoverage() ||
                    !context.Sequences.TryReserve(sequence)) return;
                NextSequence = context.Sequences.NextSequence;
                // Retain existing reliable peer-to-peer event delivery semantics.
                // A send attempt reserves identity but is not an operation receipt.
                context.Transport.BroadcastQuestSync(envelope, () =>
                    QuestMessageCodec.EnsureWireFieldCoverage() && context.IsCurrent() && target.IsNativeShapeCurrent() &&
                    QuestMessageCodec.EnsureWireFieldCoverage());
            }
            catch (Exception ex) { WarnQuestSnapshot("Quest event send deferred: " + ex.Message); }
            finally { dispatchingQuestEvent = false; }
        }

        /// <summary>
        /// Whether this member's own committed or waiting start or end absorbs the host's announcement of it. The body
        /// lives in QuestSync.LifecycleRoute.cs; a build without that file drops the call and the observer path runs.
        /// </summary>
        partial void AbsorbActingMemberAnnouncement(QuestEvent incoming, Action<bool> absorbed);

        private bool ActingMemberAbsorbs(QuestEvent incoming)
        {
            bool absorbed = false;
            AbsorbActingMemberAnnouncement(incoming, value => absorbed = value);
            return absorbed;
        }

        // The peers already logged for a refused member frame of a host-announced subtype, one line each. Cleared
        // with the session.
        private readonly HashSet<ulong> refusedQuestLifecycleFramesFrom = new HashSet<ulong>();

        /// <summary>
        /// One bounded log line per peer per session for a member's frame of a host-announced quest subtype. The
        /// frame is refused before the sequence moves and changes nothing.
        /// </summary>
        private void RefuseLegacyQuestLifecycleFrame(CSteamID sender, byte subtype)
        {
            if (!QuestAnnouncementRules.ClaimRefusalLine(refusedQuestLifecycleFramesFrom, sender.m_SteamID))
                return;
            string kind = subtype == SubTaskState ? "task state"
                : subtype == SubQuestStart ? "quest start" : "quest end";
            CoopMod.Logger.LogWarning(
                $"{LogPrefix} A {kind} frame from a peer that is not the host was refused; the host announces task states, quest starts and ends.");
        }

        private void HandleQuestEvent(QuestMessage message, CSteamID sender)
        {
            if (!QuestMessageCodec.EnsureWireFieldCoverage() || handlingFullSnapshot || capturingFullSnapshot || dispatchingFullSnapshot ||
                reconcilingSnapshot || handlingQuestEvent || dispatchingQuestEvent ||
                !IsStateReceiverReady || !IsOnline || GlobalRemoteApplyActive) return;
            byte[] body = message.CopyPayload();
            if (body == null || !QuestEventCodec.TryDecode(body, out var incoming) ||
                !QuestMessageCodec.EnsureWireFieldCoverage()) return;
            handlingQuestEvent = true;
            try
            {
                var target = new QuestEventTarget();
                if (!target.IsCurrent() || !TryCaptureQuestContext(IsHost, out var context) ||
                    !context.Transport.IsQuestMessageCurrent(sender, message) ||
                    !context.IsCurrent() || !target.IsNativeShapeCurrent() || !QuestMessageCodec.EnsureWireFieldCoverage() ||
                    !context.Sequences.CanAccept(sender.m_SteamID, incoming.Sequence)) return;

                // A task state, a quest start or a quest end is announced by the session's host alone. A member's
                // frame of one of these subtypes is refused before the sequence moves, so it decides nothing.
                if (QuestAnnouncementRules.IsHostAnnounced(incoming.Subtype) &&
                    !OpcodeOwnershipPolicy.CanApplyHostCanonical(Op.QuestSync, incoming.Subtype,
                        sender.m_SteamID == context.Session.HostSteamId))
                {
                    RefuseLegacyQuestLifecycleFrame(sender, incoming.Subtype);
                    return;
                }

                // The complete bounded grammar and source/session proof precede
                // the shared cursor. Legacy event callbacks are still one-shot,
                // non-transactional effects, not an applied baseline guarantee.
                var continuation = new QuestEventContinuation(context, target);
                if (!continuation.IsCurrent()) return;
                RecordQuestSequence(context, sender, incoming.Sequence);
                if (!continuation.IsCurrent()) return;
                switch (incoming.Subtype)
                {
                    case SubTaskState: HandleTaskState(incoming, sender, continuation); break;
                    case SubMetNpc: HandleMetNpc(incoming, sender, continuation); break;
                    case SubRemoveNpc: HandleRemoveNpc(incoming, sender, continuation); break;
                    // The member's own committed start or end ran natively here, or waits for the host's answer; the
                    // announcement of it is absorbed and never applied on the observer path on top of that call.
                    case SubQuestStart:
                        if (!ActingMemberAbsorbs(incoming)) HandleQuestStart(incoming, sender, continuation);
                        break;
                    case SubQuestEnd:
                        if (!ActingMemberAbsorbs(incoming)) HandleQuestEnd(incoming, sender, continuation);
                        break;
                }
            }
            catch (Exception ex) { WarnQuestSnapshot("Quest event application stopped: " + ex.Message); }
            finally { handlingQuestEvent = false; }
        }
    }
}
