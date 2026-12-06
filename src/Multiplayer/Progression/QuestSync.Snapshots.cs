using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    public partial class QuestSync
    {
        private object questSnapshotCycle = new object();
        private bool handlingFullSnapshot, capturingFullSnapshot, reconcilingSnapshot, dispatchingFullSnapshot;
        internal object SnapshotSubscriptionToken => StateReceiverSubscriptionCycle;
        private const float SnapshotQueueRetrySeconds = 1f;
        private float nextSnapshotQueueRetryAt;
        private float nextQuestSnapshotWarningAt;
        private QuestSnapshotState pendingCaptureState;
        private QuestSnapshotContext pendingCaptureContext;
        // The periodic lease the pending capture was taken under; null only
        // for a capture made outside the periodic sender.
        private object pendingCaptureLease;
        private static QuestSequenceState retainedQuestSequences;
        private QuestSequenceState questSequenceMirror;

        private sealed class QuestSnapshotContext
        {
            internal QuestSync Receiver;
            internal object Cycle, Subscription;
            internal SteamP2PManager Transport;
            internal SteamLobbyManager Lobby;
            internal OnlineCoopManager Online;
            internal ActorOperationSessionBinding Session;
            internal ulong WorldGenerationId;
            internal QuestSequenceState Sequences;

            internal bool IsCurrent(bool authenticate = false)
            {
                if (authenticate && (Transport == null ||
                    !Transport.TryGetStateReceiverSession(out var current) ||
                    !ReferenceEquals(current, Session))) return false;
                if (authenticate && Session.Role == ActorOperationSessionRole.Client)
                {
                    var host = new CSteamID(Session.HostSteamId);
                    if (Lobby == null || !Lobby.IsPeerCompatibilityValidated(host)) return false;
                    var lobbyId = new CSteamID(Session.LobbyId);
                    int count = SteamMatchmaking.GetNumLobbyMembers(lobbyId);
                    if (count < 2 || count > 4) return false;
                    bool foundHost = false, foundLocal = false;
                    for (int i = 0; i < count; i++)
                    {
                        ulong member = SteamMatchmaking.GetLobbyMemberByIndex(lobbyId, i).m_SteamID;
                        foundHost |= member == Session.HostSteamId;
                        foundLocal |= member == Session.LocalActorSteamId;
                    }
                    if (!foundHost || !foundLocal) return false;
                    // Membership/compatibility queries may run callbacks after
                    // the first identity proof. Finish callback-capable work with
                    // a fresh current-session check, then only passive guards.
                    if (!Transport.TryGetStateReceiverSession(out var afterMembership) ||
                        !ReferenceEquals(afterMembership, Session)) return false;
                }
                return (Sequences == null || ReferenceEquals(retainedQuestSequences, Sequences)) &&
                    SyncBehaviour.IsCapturedWorldGenerationCurrent(Transport, WorldGenerationId) &&
                    Receiver != null && ReferenceEquals(Instance, Receiver) &&
                    ReferenceEquals(Receiver.questSnapshotCycle, Cycle) &&
                    ReferenceEquals(Receiver.StateReceiverSubscriptionCycle, Subscription) &&
                    Receiver.IsStateReceiverReady && MainGame.game_started &&
                    ReferenceEquals(SteamP2PManager.Instance, Transport) &&
                    ReferenceEquals(SteamLobbyManager.Instance, Lobby) &&
                    Lobby != null && Lobby.IsInLobby && Lobby.CurrentLobbyID.m_SteamID == Session.LobbyId &&
                    ReferenceEquals(OnlineCoopManager.Instance, Online) &&
                    Online != null && Online.IsOnlineCoopEnabled &&
                    Online.IsHost == (Session.Role == ActorOperationSessionRole.Host) &&
                    Transport.IsStateReceiverSessionBound(Session);
            }
        }

        private bool TryCaptureQuestContext(bool host, out QuestSnapshotContext context)
        {
            context = new QuestSnapshotContext
            {
                Receiver = this, Cycle = questSnapshotCycle, Subscription = StateReceiverSubscriptionCycle,
                Transport = SteamP2PManager.Instance, Lobby = SteamLobbyManager.Instance, Online = OnlineCoopManager.Instance
            };
            if (!QuestMessageCodec.EnsureWireFieldCoverage() || context.Transport == null ||
                !context.Transport.TryGetStateReceiverSession(out var session) ||
                session == null || session.Role != (host ? ActorOperationSessionRole.Host : ActorOperationSessionRole.Client))
                return false;
            context.Session = session;
            // Pin the host-issued generation, including the zero value that
            // means "no activated world". The periodic lease intentionally
            // admits that state, but a later activation or a different
            // generation still retires this custody and its sequence namespace.
            if (!SyncBehaviour.TryCaptureWorldGenerationId(context.Transport,
                    out context.WorldGenerationId) && retainedQuestSequences != null &&
                retainedQuestSequences.MatchesSession(session))
                context.WorldGenerationId = retainedQuestSequences.WorldGenerationId;
            if (!context.IsCurrent(true) || !QuestMessageCodec.EnsureWireFieldCoverage()) return false;
            if (retainedQuestSequences == null ||
                !retainedQuestSequences.Matches(session, context.WorldGenerationId))
            {
                retainedQuestSequences = new QuestSequenceState(session,
                    context.WorldGenerationId);
                LastSentFingerprint = string.Empty;
                ForceNextSend = true;
                nextSnapshotQueueRetryAt = 0f;
            }
            context.Sequences = retainedQuestSequences;
            if (!ReferenceEquals(questSequenceMirror, context.Sequences))
            {
                questSequenceMirror = context.Sequences;
                ClearSequences();
                foreach (var accepted in context.Sequences.Received)
                    RecordAcceptedSequence(accepted.Value, new CSteamID(accepted.Key));
            }
            NextSequence = context.Sequences.NextSequence;
            return context.IsCurrent() && QuestMessageCodec.EnsureWireFieldCoverage();
        }

        // The retained fence outlives component and subscription resets on
        // purpose, but a released peer is a different trigger: its next
        // membership restarts at zero. Only the current receiver retires the
        // entry, and it never re-seeds the base mirror, so the cursor the
        // release just forgot stays forgotten.
        protected override void OnPeerSequencesForgotten(ulong peerSteamId)
        {
            if (peerSteamId == 0UL || !ReferenceEquals(Instance, this)) return;
            QuestSequenceState retained = retainedQuestSequences;
            if (retained != null) retained.Forget(peerSteamId);
        }

        private void RecordQuestSequence(QuestSnapshotContext context, CSteamID sender, uint sequence)
        {
            context.Sequences.RecordAccepted(sender.m_SteamID, sequence);
            RecordAcceptedSequence(sequence, sender);
        }

        public override void SendLocalSnapshot(bool force)
        {
            if (!QuestMessageCodec.EnsureWireFieldCoverage() || handlingFullSnapshot || capturingFullSnapshot || reconcilingSnapshot || dispatchingFullSnapshot ||
                handlingQuestEvent || dispatchingQuestEvent ||
                !IsStateReceiverReady || !IsHost || !ShouldSend() || GlobalRemoteApplyActive ||
                Time.realtimeSinceStartup < nextSnapshotQueueRetryAt) return;
            // Keep the existing periodic milestone recovery, explicitly outside
            // serialization. A future targeted capture must not grant items.
            reconcilingSnapshot = true;
            try
            {
                if (!QuestSnapshotState.TryCapture(0, out var before))
                {
                    WarnQuestSnapshot("Full quest refresh deferred: native data is incomplete, ambiguous or exceeds the snapshot bounds.");
                    return;
                }
                if (!TryCaptureQuestContext(true, out var context) || !before.IsStillCurrent()) return;
                // The slow-frame line names this pass apart from the capture.
                long milestonesStarted = GraveyardKeeperCoop.Utils.FrameProfiler.BeginSection();
                ReconcileCurrentTaskMilestones();
                if (milestonesStarted != 0L)
                    GraveyardKeeperCoop.Utils.FrameProfiler.RecordFrameOnly("Quest.Milestones",
                        System.Diagnostics.Stopwatch.GetTimestamp() - milestonesStarted);
                if (!context.IsCurrent(true) || !before.IsLifetimeCurrent() ||
                    !QuestMessageCodec.EnsureWireFieldCoverage()) return;
                base.SendLocalSnapshot(force);
            }
            catch (Exception ex) { WarnQuestSnapshot("Periodic quest reconciliation deferred: " + ex.Message); }
            finally { reconcilingSnapshot = false; pendingCaptureState = null; pendingCaptureContext = null; pendingCaptureLease = null; }
        }

        protected override byte[] CaptureSnapshot(out string fingerprint)
        {
            fingerprint = null;
            if (!QuestMessageCodec.EnsureWireFieldCoverage() || dispatchingFullSnapshot || dispatchingQuestEvent || handlingQuestEvent) return null;
            pendingCaptureState = null;
            pendingCaptureContext = null;
            pendingCaptureLease = null;
            if (handlingFullSnapshot || capturingFullSnapshot || !IsStateReceiverReady ||
                !IsHost || GlobalRemoteApplyActive) return null;
            capturingFullSnapshot = true;
            try
            {
                if (!QuestSnapshotState.TryCapture(0, out var capture))
                {
                    WarnQuestSnapshot("Quest capture rejected: native data does not fit the complete snapshot contract.");
                    return null;
                }
                if (!TryCaptureQuestContext(true, out var context) || !capture.IsStillCurrent()) return null;
                uint sequence = context.Sequences.NextSequence;
                var source = capture.Snapshot;
                if (sequence == uint.MaxValue || !QuestSnapshotCodec.TryCreate(sequence, source.Npcs,
                    source.ActiveQuests, source.SucceededQuests, source.FailedQuests, source.ExecutedQuests,
                    out var numbered) || !QuestSnapshotCodec.TryEncode(numbered, out var body) ||
                    !QuestMessageCodec.TryEncode(context.Session.LobbyId, context.Session.HostSteamId,
                        context.Session.Epoch, context.Session.LocalActorSteamId, body, out var bytes)) return null;
                string content = QuestSnapshotCodec.ContentFingerprint(capture.Snapshot);
                if (content == null || !context.IsCurrent(true) || !capture.IsStillCurrent() ||
                    !IsActivePeriodicSnapshotLeaseCurrent ||
                    !QuestMessageCodec.EnsureWireFieldCoverage() ||
                    !context.Sequences.TryReserve(sequence)) return null;
                NextSequence = context.Sequences.NextSequence;
                fingerprint = content;
                pendingCaptureState = capture;
                pendingCaptureContext = context;
                pendingCaptureLease = activeSyncSequenceOperation;
                return bytes;
            }
            finally { capturingFullSnapshot = false; }
        }

        private void BroadcastPreparedQuestSnapshot(byte[] payload)
        {
            if (dispatchingFullSnapshot) return;
            var capture = pendingCaptureState;
            var context = pendingCaptureContext;
            object lease = pendingCaptureLease;
            pendingCaptureState = null;
            pendingCaptureContext = null;
            pendingCaptureLease = null;
            bool accepted = false;
            dispatchingFullSnapshot = true;
            try
            {
                if (capture == null || context == null || !context.IsCurrent(true) || !capture.IsStillCurrent()) return;
                accepted = context.Transport.BroadcastQuestSnapshot(payload, () =>
                    // The transport owns the final live Steam/roster checks.
                    // No callback-capable query may follow those checks here.
                    (lease == null || IsPeriodicSnapshotLeaseCurrent(lease)) &&
                    context.IsCurrent() && capture.IsStillCurrent());
            }
            catch (Exception ex) { WarnQuestSnapshot("Quest snapshot queue admission deferred: " + ex.Message); }
            finally
            {
                dispatchingFullSnapshot = false;
                if (!accepted)
                {
                    // PeriodicSyncBehaviour updates its fingerprint before dispatch.
                    // Rejected/failed queue admission cannot suppress the next
                    // identical-content refresh. Its recapture reserves a new sequence.
                    LastSentFingerprint = string.Empty;
                    ForceNextSend = true;
                    // ForceNextSend bypasses the base periodic interval. Keep
                    // persistent backpressure from recapturing every frame.
                    nextSnapshotQueueRetryAt = Time.realtimeSinceStartup + SnapshotQueueRetrySeconds;
                }
                else nextSnapshotQueueRetryAt = 0f;
            }
        }

        private void HandleFullSnapshot(QuestMessage message, CSteamID sender) =>
            ApplyFullSnapshot(message, sender, null);

        private QuestBaselineApplyResult ApplyFullSnapshot(QuestMessage message, CSteamID sender, Func<bool> isStillReady)
        {
            // Decode the complete detached payload before reading native lists,
            // touching the sequence cursor, looking up definitions or repairing
            // story effects. Events use the same session and per-origin fence.
            if (!QuestMessageCodec.EnsureWireFieldCoverage() || handlingFullSnapshot || capturingFullSnapshot || reconcilingSnapshot || dispatchingFullSnapshot ||
                handlingQuestEvent || dispatchingQuestEvent ||
                !IsStateReceiverReady || !IsOnline || GlobalRemoteApplyActive ||
                !QuestSnapshotCodec.TryDecode(message.CopyPayload(), out var incoming)) return QuestBaselineApplyResult.Rejected;
            handlingFullSnapshot = true;
            bool published = false;
            ReceiverBaselineLifetime publicationLifetime = null;
            try
            {
                if (!QuestSnapshotState.TryCapture(0, out var native) ||
                    !TryCaptureQuestContext(false, out var context) ||
                    !context.Transport.IsQuestMessageCurrent(sender, message) || !context.IsCurrent() ||
                    !native.IsStillCurrent()) return QuestBaselineApplyResult.Rejected;
                if (!context.Sequences.CanAccept(sender.m_SteamID, incoming.Sequence))
                {
                    if (isStillReady == null || !isStillReady()) return QuestBaselineApplyResult.Rejected;
                    return QuestMessageCodec.EnsureWireFieldCoverage() && context.IsCurrent() && native.IsStillCurrent()
                        ? QuestBaselineApplyResult.Stale : QuestBaselineApplyResult.Rejected;
                }
                if (!native.TryPrepareDefinitions(incoming, out var definitions))
                {
                    WarnQuestSnapshot("Quest refresh deferred: a required definition is unavailable or native state changed during preparation.");
                    return QuestBaselineApplyResult.Rejected;
                }
                if (!context.IsCurrent(true) || !native.IsStillCurrent()) return QuestBaselineApplyResult.Rejected;

                var previousSucceeded = new HashSet<string>(native.Succeeded, StringComparer.Ordinal);
                if (!TryCaptureTaskStates(native.KnownNpcs, out var previousTasks) ||
                    !TryBuildPreparedNpcs(incoming.Npcs, out var preparedNpcs)) return QuestBaselineApplyResult.Rejected;
                // Preserve the existing crossed-event task policy on detached
                // objects. Alias/catalog callbacks cannot publish partial lists.
                if (!TryMergeTaskStates(preparedNpcs, previousTasks)) return QuestBaselineApplyResult.Rejected;
                var succeeded = MergeQuestIds(incoming.SucceededQuests, native.Succeeded);
                var failed = MergeQuestIds(incoming.FailedQuests, native.Failed);
                var succeededSet = new HashSet<string>(succeeded, StringComparer.Ordinal);
                failed.RemoveAll(id => succeededSet.Contains(id)); // established success-wins policy
                var terminal = new HashSet<string>(succeeded, StringComparer.Ordinal);
                terminal.UnionWith(failed);
                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return QuestBaselineApplyResult.Rejected;
                var preparedQuests = new List<QuestState>();
                foreach (var current in native.Active)
                    if (!terminal.Contains(current.definition.id))
                    {
                        if (!QuestMessageCodec.EnsureWireFieldCoverage()) return QuestBaselineApplyResult.Rejected;
                        var retained = new QuestState();
                        if (!QuestMessageCodec.EnsureWireFieldCoverage()) return QuestBaselineApplyResult.Rejected;
                        retained.definition = current.definition;
                        retained.state = current.state;
                        retained.start_time = current.start_time;
                        if (!QuestMessageCodec.EnsureWireFieldCoverage()) return QuestBaselineApplyResult.Rejected;
                        preparedQuests.Add(retained);
                    }
                var newDefinitions = new List<QuestDefinition>();
                for (int i = 0; i < incoming.ActiveQuests.Count; i++)
                {
                    var record = incoming.ActiveQuests[i];
                    if (terminal.Contains(record.QuestId)) continue;
                    if (!QuestMessageCodec.EnsureWireFieldCoverage()) return QuestBaselineApplyResult.Rejected;
                    var candidate = new QuestState();
                    if (!QuestMessageCodec.EnsureWireFieldCoverage()) return QuestBaselineApplyResult.Rejected;
                    candidate.definition = definitions[i];
                    candidate.state = (QuestState.State)record.State;
                    candidate.start_time = record.StartTime;
                    if (!QuestMessageCodec.EnsureWireFieldCoverage()) return QuestBaselineApplyResult.Rejected;
                    int existing = preparedQuests.FindIndex(q => string.Equals(q.definition.id, record.QuestId, StringComparison.Ordinal));
                    if (existing >= 0) preparedQuests[existing] = candidate;
                    else { preparedQuests.Add(candidate); newDefinitions.Add(definitions[i]); }
                }
                if (!TryCreatePreparedQuestProjection(incoming.Sequence, preparedNpcs, preparedQuests,
                        succeeded, failed, incoming.ExecutedQuests, out var merged)) return QuestBaselineApplyResult.Rejected;
                if (isStillReady != null)
                {
                    // The legacy merge can legitimately retain crossed local
                    // progress. Such a candidate is not host-equal and must not
                    // earn an Applied receipt or be mislabeled Stale.
                    if (!QuestSharedProjection.SameFacts(merged, incoming))
                    {
                        WarnQuestSnapshot("Quest receiver baseline pending: the established merge retains different shared quest records.");
                        return QuestBaselineApplyResult.Rejected;
                    }
                    // Admission ignores ordering and Unknown/absence only.
                    // Install the exact offered order and explicit Unknown task
                    // records so the receipt certifies the offered projection.
                    if (!TryBuildPreparedNpcs(incoming.Npcs, out preparedNpcs)) return QuestBaselineApplyResult.Rejected;
                    preparedQuests = new List<QuestState>(incoming.ActiveQuests.Count);
                    for (int i = 0; i < incoming.ActiveQuests.Count; i++)
                    {
                        var record = incoming.ActiveQuests[i];
                        if (!QuestMessageCodec.EnsureWireFieldCoverage()) return QuestBaselineApplyResult.Rejected;
                        var candidate = new QuestState();
                        if (!QuestMessageCodec.EnsureWireFieldCoverage()) return QuestBaselineApplyResult.Rejected;
                        candidate.definition = definitions[i];
                        candidate.state = (QuestState.State)record.State;
                        candidate.start_time = record.StartTime;
                        if (!QuestMessageCodec.EnsureWireFieldCoverage()) return QuestBaselineApplyResult.Rejected;
                        preparedQuests.Add(candidate);
                    }
                    succeeded = new List<string>(incoming.SucceededQuests);
                    failed = new List<string>(incoming.FailedQuests);
                    publicationLifetime = PrepareReceiverBaselineLifetime(native, context);
                }
                var executed = new List<string>(incoming.ExecutedQuests);
                // Allocate every destination buffer before the final callback
                // proof. No list can allocate midway through publication.
                EnsureQuestListCapacity(native.Npcs, preparedNpcs.npcs.Count);
                EnsureQuestListCapacity(native.Active, preparedQuests.Count);
                EnsureQuestListCapacity(native.Succeeded, succeeded.Count);
                EnsureQuestListCapacity(native.Failed, failed.Count);
                EnsureQuestListCapacity(native.Executed, executed.Count);
                if (!context.Transport.IsQuestMessageCurrent(sender, message) ||
                    (isStillReady != null && !isStillReady()) || !context.IsCurrent() || !native.IsStillCurrent() ||
                    !native.AreDefinitionsCurrent(incoming, definitions) ||
                    !NativeQuestRecordBoundary.TryValidatePrepared(preparedNpcs, preparedQuests, out _) ||
                    native.Npcs.Capacity < preparedNpcs.npcs.Count || native.Active.Capacity < preparedQuests.Count ||
                    native.Succeeded.Capacity < succeeded.Count || native.Failed.Capacity < failed.Count ||
                    native.Executed.Capacity < executed.Count ||
                    !QuestMessageCodec.EnsureWireFieldCoverage() ||
                    !context.Sequences.CanAccept(sender.m_SteamID, incoming.Sequence)) return QuestBaselineApplyResult.Rejected;

                // Sequence dictionaries may grow; finish that before the
                // allocation/callback-free list publication below. No native
                // effect runs between consuming the cursor and installing data.
                RecordQuestSequence(context, sender, incoming.Sequence);
                // Keep native owners and top-level list identities, including
                // unrelated transient execution queues. Periodic traffic still
                // publishes the legacy merge; targeted traffic publishes exactly
                // the offer which passed the preserved-fact comparison above.
                native.Npcs.Clear(); native.Npcs.AddRange(preparedNpcs.npcs);
                native.Active.Clear(); native.Active.AddRange(preparedQuests);
                native.Succeeded.Clear(); native.Succeeded.AddRange(succeeded);
                native.Failed.Clear(); native.Failed.AddRange(failed);
                native.Executed.Clear(); native.Executed.AddRange(executed);
                if (isStillReady != null) receiverBaselineLifetime = publicationLifetime;
                published = true;

                // Only enqueue presentation after publication. This must not
                // redraw UI inside the shared-record/receipt transaction, and
                // must survive later story-reconciliation failures.
                KnownNpcJournalRefresh.NotifyPublished(native.KnownNpcs);

                ReconcilePublishedQuestSnapshot(context, native, incoming, definitions, newDefinitions, previousSucceeded);
            }
            catch (Exception ex) { WarnQuestSnapshot("Quest snapshot deferred; post-publication effects may be partial: " + ex.Message); }
            finally { handlingFullSnapshot = false; }
            // Applied is historical shared-record evidence, not a claim that
            // later scripts, personal grants or presentation completed. Losing
            // that native/receiver/session lifetime still invalidates the result.
            return published && QuestMessageCodec.EnsureWireFieldCoverage() &&
                (isStillReady == null || publicationLifetime.IsCurrent())
                ? QuestBaselineApplyResult.Applied : QuestBaselineApplyResult.Rejected;
        }

        private void ReconcilePublishedQuestSnapshot(QuestSnapshotContext context, QuestSnapshotState native,
            QuestSnapshot incoming, QuestDefinition[] definitions, List<QuestDefinition> newDefinitions,
            HashSet<string> previousSucceeded)
        {
            bool Continue() => context.IsCurrent(true) && native.AreDefinitionsCurrent(incoming, definitions);
            foreach (var definition in newDefinitions)
            {
                if (!Continue()) return;
                definition.InitQuestEndTriggers();
            }
            if (!Continue()) return;
            QuestSideEffectSync.ReconcileCurrentQuestEffects();
            if (!Continue()) return;
            QuestSideEffectSync.ApplyNewSucceededQuests(previousSucceeded, native.Succeeded);
            if (!Continue()) return;
            ReconcileCurrentTaskMilestones();
            if (!Continue()) return;
            QuestSideEffectSync.ReconcileCompletedCutscenePersonalItemGrants();
            if (!Continue()) return;
            ApplyEchoSuppress();
            ForceNextSend = true;
            GUIElements.me?.quest_list?.Redraw();
            if (!Continue()) return;
            GUIElements.me?.relation?.npc_tasks?.Redraw();
            CoopMod.Logger.LogInfo(LogPrefix + " Published validated quest/NPC snapshot; story reconciliation is separate.");
        }

        private static void EnsureQuestListCapacity<T>(List<T> list, int count)
        {
            if (list.Capacity < count) list.Capacity = count;
        }

        private static bool TryCreatePreparedQuestProjection(uint sequence, KnownNPCList known,
            List<QuestState> active, IList<string> succeeded, IList<string> failed, IList<string> executed,
            out QuestSnapshot snapshot)
        {
            snapshot = null;
            if (!NativeQuestRecordBoundary.TryValidatePrepared(known, active, out _)) return false;
            var npcs = new List<QuestNpcSnapshot>();
            foreach (var npc in known.npcs)
            {
                var tasks = new List<QuestTaskSnapshot>();
                foreach (var task in npc.tasks) tasks.Add(new QuestTaskSnapshot(task.id, (int)task.state));
                npcs.Add(new QuestNpcSnapshot(npc.npc_id, tasks));
            }
            var quests = new List<QuestActiveSnapshot>();
            foreach (var quest in active)
                quests.Add(new QuestActiveSnapshot(quest.definition.id, (int)quest.state, quest.start_time));
            return QuestSnapshotCodec.TryCreate(sequence, npcs, quests, succeeded, failed, executed, out snapshot);
        }

        private static bool TryBuildPreparedNpcs(IList<QuestNpcSnapshot> records, out KnownNPCList prepared)
        {
            prepared = null;
            if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
            var candidate = new KnownNPCList();
            if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
            foreach (QuestNpcSnapshot record in records)
            {
                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                var npc = new KnownNPC();
                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                npc.npc_id = record.NpcId;
                foreach (QuestTaskSnapshot task in record.Tasks)
                {
                    var nativeTask = new KnownNPC.TaskState();
                    if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                    nativeTask.id = task.Id;
                    nativeTask.state = (KnownNPC.TaskState.State)task.State;
                    if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                    npc.tasks.Add(nativeTask);
                }
                if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
                candidate.npcs.Add(npc);
            }
            if (!QuestMessageCodec.EnsureWireFieldCoverage()) return false;
            prepared = candidate;
            return true;
        }

        private static List<string> MergeQuestIds(IList<string> incoming, IList<string> existing)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in incoming) if (seen.Add(id)) result.Add(id);
            foreach (var id in existing) if (seen.Add(id)) result.Add(id);
            return result;
        }

        private void WarnQuestSnapshot(string message)
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < nextQuestSnapshotWarningAt) return;
            nextQuestSnapshotWarningAt = now + 5f;
            CoopMod.Logger.LogWarning(LogPrefix + " " + message);
        }
    }
}
