using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One entry of native QuestSystem's current-quest list, as plain values:
    /// the definition id, native QuestState.State (Failed=-1, InProgress=0,
    /// Succeeded=1) and QuestState.start_time.
    /// </summary>
    public readonly struct QuestLegacyActiveQuest
    {
        public QuestLegacyActiveQuest(string questId, int state, long startTime)
        {
            QuestId = questId;
            State = state;
            StartTime = startTime;
        }

        public string QuestId { get; }
        public int State { get; }
        public long StartTime { get; }
    }

    /// <summary>
    /// One native KnownNPC.TaskState: the task id and the native state number
    /// (Visible=0, Complete=1, Unknown=2).
    /// </summary>
    public readonly struct QuestLegacyTask
    {
        public QuestLegacyTask(string taskId, int state)
        {
            TaskId = taskId;
            State = state;
        }

        public string TaskId { get; }
        public int State { get; }
    }

    /// <summary>One native KnownNPC: its id and its task rows.</summary>
    public sealed class QuestLegacyNpc
    {
        public QuestLegacyNpc(string npcId, IReadOnlyList<QuestLegacyTask> tasks)
        {
            NpcId = npcId;
            Tasks = tasks;
        }

        public string NpcId { get; }
        public IReadOnlyList<QuestLegacyTask> Tasks { get; }
    }

    /// <summary>
    /// The five lists today's quest snapshot and native save carry: current
    /// quests, succeeded ids, failed ids, executed ids, and known NPCs with
    /// their tasks. A projection fills every list in ordinal id order.
    /// </summary>
    public sealed class QuestLegacyLists
    {
        internal QuestLegacyLists(
            QuestLegacyActiveQuest[] active,
            string[] succeeded,
            string[] failed,
            string[] executed,
            QuestLegacyNpc[] npcs)
        {
            Active = active;
            Succeeded = succeeded;
            Failed = failed;
            Executed = executed;
            Npcs = npcs;
        }

        public IReadOnlyList<QuestLegacyActiveQuest> Active { get; }
        public IReadOnlyList<string> Succeeded { get; }
        public IReadOnlyList<string> Failed { get; }
        public IReadOnlyList<string> Executed { get; }
        public IReadOnlyList<QuestLegacyNpc> Npcs { get; }
    }

    /// <summary>
    /// The two-way bridge between the lifecycle ledger and today's five quest
    /// lists.
    ///
    /// Why it exists: a baseline, a save or a late join that moves to the
    /// ledger starts from lists, and a peer or a save that still speaks lists
    /// must be given them back. Writing both directions once, with the rules
    /// the mod already applies to those lists, keeps every later adopter from
    /// inventing its own.
    ///
    /// It takes plain values only, so it links without the snapshot codec. It
    /// is NOT wired: nothing captures native lists into it or installs its
    /// output, and it does not decide who may supply the lists.
    /// </summary>
    public static class QuestLifecycleLegacyProjection
    {
        public const int NativeQuestFailed = -1;
        public const int NativeQuestInProgress = 0;
        public const int NativeQuestSucceeded = 1;

        /// <summary>
        /// How many raw entries one id list may hold. Native appends to its
        /// succeeded list every time a repeatable quest completes, so a list
        /// is longer than the number of quests; this keeps the pass over it
        /// bounded all the same.
        /// </summary>
        public const int MaxLegacyListEntries = 16 * QuestLifecycleLedger.MaxQuests;

        private sealed class QuestPlan
        {
            internal bool Active;
            internal long StartTime;
            internal bool Succeeded;
            internal bool Failed;
            internal bool Executed;
            internal bool OneTime;
        }

        /// <summary>
        /// Builds a ledger that stands for the five lists, or refuses them
        /// whole. Every quest is declared and then moved by legacy adoptions
        /// that name no operation, because the lists have none to give.
        ///
        /// The rules, all taken from what the mod does to these lists today:
        /// a repeated id in a terminal or executed list counts once (first
        /// occurrence); an id in both terminal lists is succeeded (success
        /// wins); a one-time quest that is both current and terminal is
        /// terminal, while a repeatable one keeps its history and stays
        /// current; every current or terminal quest is executed; a task at
        /// Unknown is the same as no task. The native state number of a
        /// current quest is checked and then not stored, because native
        /// recomputes it on every CheckQuestsState.
        ///
        /// Refused, with nothing built: a null list or entry, an id that is
        /// empty, ill-formed or too long, a current quest named twice (it
        /// would have two start times), an NPC or a task named twice, an
        /// undefined state number, and more rows than the ledger holds.
        /// <paramref name="isOneTime"/> is asked once per quest id, in ordinal
        /// order, before anything is built. Only the ids the lists name are
        /// declared; the caller declares the rest of its definitions after.
        /// </summary>
        public static bool TryAdopt(
            IReadOnlyList<QuestLegacyActiveQuest> active,
            IReadOnlyList<string> succeeded,
            IReadOnlyList<string> failed,
            IReadOnlyList<string> executed,
            IReadOnlyList<QuestLegacyNpc> npcTasks,
            Func<string, bool> isOneTime,
            out QuestLifecycleLedger ledger)
        {
            ledger = null;
            if (active == null || succeeded == null || failed == null || executed == null ||
                npcTasks == null || isOneTime == null ||
                active.Count > QuestLifecycleLedger.MaxQuests ||
                succeeded.Count > MaxLegacyListEntries ||
                failed.Count > MaxLegacyListEntries ||
                executed.Count > MaxLegacyListEntries ||
                npcTasks.Count > QuestLifecycleLedger.MaxNpcs)
                return false;

            // 1. Read the quest lists into one plan per id. Marking a flag
            //    twice is the first-occurrence rule: a repeat changes nothing.
            var plans = new Dictionary<string, QuestPlan>(StringComparer.Ordinal);
            QuestPlan plan;
            for (int index = 0; index < succeeded.Count; index++)
            {
                if (!TryGetPlan(plans, succeeded[index], out plan))
                    return false;
                plan.Succeeded = true;
            }

            for (int index = 0; index < failed.Count; index++)
            {
                if (!TryGetPlan(plans, failed[index], out plan))
                    return false;
                plan.Failed = true;
            }

            for (int index = 0; index < executed.Count; index++)
            {
                if (!TryGetPlan(plans, executed[index], out plan))
                    return false;
                plan.Executed = true;
            }

            for (int index = 0; index < active.Count; index++)
            {
                QuestLegacyActiveQuest quest = active[index];
                if (quest.State != NativeQuestFailed && quest.State != NativeQuestInProgress &&
                    quest.State != NativeQuestSucceeded)
                    return false;
                if (!TryGetPlan(plans, quest.QuestId, out plan) || plan.Active)
                    return false;
                plan.Active = true;
                plan.StartTime = quest.StartTime;
            }

            // 2. Check every NPC and task, and copy them, before the callback
            //    below runs: nothing after this point reads the caller's lists.
            var npcIds = new HashSet<string>(StringComparer.Ordinal);
            var taskIds = new HashSet<string>(StringComparer.Ordinal);
            var orderedNpcs = new QuestLegacyNpc[npcTasks.Count];
            for (int index = 0; index < orderedNpcs.Length; index++)
            {
                QuestLegacyNpc npc = npcTasks[index];
                if (npc == null || npc.Tasks == null ||
                    !QuestLedgerText.IsBoundedId(npc.NpcId, QuestLifecycleLedger.MaxIdBytes) ||
                    !npcIds.Add(npc.NpcId) ||
                    npc.Tasks.Count > QuestLifecycleLedger.MaxTasksPerNpc)
                    return false;

                taskIds.Clear();
                var rows = new QuestLegacyTask[npc.Tasks.Count];
                for (int task = 0; task < rows.Length; task++)
                {
                    QuestLegacyTask row = npc.Tasks[task];
                    QuestTaskState state;
                    if (!QuestLedgerText.IsBoundedId(row.TaskId, QuestLifecycleLedger.MaxIdBytes) ||
                        !taskIds.Add(row.TaskId) ||
                        !QuestTaskPolicy.TryFromNative(row.State, out state))
                        return false;
                    rows[task] = row;
                }

                Array.Sort(rows, (left, right) => string.CompareOrdinal(left.TaskId, right.TaskId));
                orderedNpcs[index] = new QuestLegacyNpc(npc.NpcId, rows);
            }

            Array.Sort(orderedNpcs, (left, right) => string.CompareOrdinal(left.NpcId, right.NpcId));

            // 3. Ask about each quest once, then settle the conflicts.
            var questIds = new string[plans.Count];
            plans.Keys.CopyTo(questIds, 0);
            Array.Sort(questIds, StringComparer.Ordinal);
            bool restoreExecutedOnly = false;
            for (int index = 0; index < questIds.Length; index++)
            {
                plan = plans[questIds[index]];
                plan.OneTime = isOneTime(questIds[index]);
                if (plan.Succeeded)
                    plan.Failed = false;
                if (plan.OneTime && (plan.Succeeded || plan.Failed))
                    plan.Active = false;
                if (plan.Executed && !plan.Active && !plan.Succeeded && !plan.Failed)
                    restoreExecutedOnly = true;
            }

            // 4. Build. Every step must apply; anything else means the plan
            //    and the ledger disagree, and the whole adoption is refused.
            var working = new QuestLifecycleLedger();
            QuestLifecycleRecord record;
            for (int index = 0; index < questIds.Length; index++)
            {
                string questId = questIds[index];
                plan = plans[questId];
                if (working.Declare(questId, plan.OneTime, out record) != QuestLifecycleResult.Applied)
                    return false;

                if (plan.Succeeded || plan.Failed)
                {
                    QuestLifecycleOutcome outcome = plan.Succeeded
                        ? QuestLifecycleOutcome.Success
                        : QuestLifecycleOutcome.Failure;
                    if (working.Apply(questId, QuestLifecycleTransition.AdoptLegacy, record.Revision,
                            QuestOperationRef.Absent, outcome, 0L, out record) != QuestLifecycleResult.Applied)
                        return false;
                }

                if (plan.Active &&
                    working.Apply(questId, QuestLifecycleTransition.AdoptLegacy, record.Revision,
                        QuestOperationRef.Absent, QuestLifecycleOutcome.None, plan.StartTime, out record) !=
                    QuestLifecycleResult.Applied)
                    return false;
            }

            for (int index = 0; index < orderedNpcs.Length; index++)
            {
                QuestLegacyNpc npc = orderedNpcs[index];
                QuestNpcRecord npcRecord;
                if (working.ApplyMembership(npc.NpcId, QuestNpcMembership.Met, 0UL,
                        QuestOperationRef.Absent, out npcRecord) != QuestTaskResult.Applied)
                    return false;

                for (int task = 0; task < npc.Tasks.Count; task++)
                {
                    QuestTaskState state;
                    QuestTaskRecord taskRecord;
                    if (!QuestTaskPolicy.TryFromNative(npc.Tasks[task].State, out state))
                        return false;
                    if (state != QuestTaskState.Unknown &&
                        working.ApplyTaskState(npc.NpcId, npc.Tasks[task].TaskId, state, 0UL,
                            QuestOperationRef.Absent, out taskRecord) != QuestTaskResult.Applied)
                        return false;
                }
            }

            if (!restoreExecutedOnly)
            {
                ledger = working;
                return true;
            }

            // 5. An id found only in the executed list: the quest ran once and
            //    left no other trace. No transition produces "unstarted but
            //    executed" without an operation, so those rows are written
            //    through the record rules and the ledger is restored whole.
            //    Dropping the mark instead would let a one-time quest qualify again.
            QuestLifecycleRecord[] records = working.CopyRecords();
            for (int index = 0; index < records.Length; index++)
            {
                plan = plans[records[index].QuestId];
                if (!plan.Executed || plan.Active || plan.Succeeded || plan.Failed)
                    continue;
                if (!QuestLifecycleRecord.TryCreate(
                        records[index].QuestId, QuestLifecycleState.Unstarted, records[index].Revision,
                        plan.OneTime, true, QuestOperationRef.Absent, QuestOperationRef.Absent,
                        QuestLifecycleOutcome.None, 0L, 0u, false, false, out records[index]))
                    return false;
            }

            QuestNpcRecord[] npcRecords = working.CopyNpcs();
            var taskRecords = new List<QuestTaskRecord>();
            for (int index = 0; index < npcRecords.Length; index++)
                taskRecords.AddRange(working.CopyTasks(npcRecords[index].NpcId));
            return QuestLifecycleLedger.TryRestore(
                working.LedgerRevision, records, npcRecords, taskRecords, out ledger);
        }

        /// <summary>
        /// The pure part of the call-site helper for one legacy adoption: from
        /// the five lists it works out the ledger the adoption would install,
        /// and whether that ledger reads back as different lists from the
        /// ledger the host already holds. It reads no native state, changes
        /// neither ledger and is called by no product code yet.
        ///
        /// Returns false, with <paramref name="adopted"/> null, when
        /// <see cref="TryAdopt"/> refuses the lists, so the call site keeps
        /// what it had. Otherwise <paramref name="changed"/> is false when
        /// <paramref name="current"/> already projects to the same five lists,
        /// which makes an adoption on load or on join that repeats an earlier
        /// one a no-op. A null <paramref name="current"/> is always changed.
        /// </summary>
        public static bool TryPlanAdoption(
            IReadOnlyList<QuestLegacyActiveQuest> active,
            IReadOnlyList<string> succeeded,
            IReadOnlyList<string> failed,
            IReadOnlyList<string> executed,
            IReadOnlyList<QuestLegacyNpc> npcTasks,
            Func<string, bool> isOneTime,
            QuestLifecycleLedger current,
            out QuestLifecycleLedger adopted,
            out bool changed)
        {
            adopted = null;
            changed = false;
            if (!TryAdopt(active, succeeded, failed, executed, npcTasks, isOneTime, out adopted))
            {
                adopted = null;
                return false;
            }

            changed = current == null || !SameLists(Project(current), Project(adopted));
            return true;
        }

        /// <summary>Whether two projections hold the same five lists, element by element.</summary>
        private static bool SameLists(QuestLegacyLists left, QuestLegacyLists right)
        {
            if (!SameIds(left.Succeeded, right.Succeeded) || !SameIds(left.Failed, right.Failed) ||
                !SameIds(left.Executed, right.Executed) ||
                left.Active.Count != right.Active.Count || left.Npcs.Count != right.Npcs.Count)
                return false;

            for (int index = 0; index < left.Active.Count; index++)
            {
                QuestLegacyActiveQuest a = left.Active[index];
                QuestLegacyActiveQuest b = right.Active[index];
                if (!string.Equals(a.QuestId, b.QuestId, StringComparison.Ordinal) || a.State != b.State ||
                    a.StartTime != b.StartTime)
                    return false;
            }

            for (int index = 0; index < left.Npcs.Count; index++)
            {
                QuestLegacyNpc a = left.Npcs[index];
                QuestLegacyNpc b = right.Npcs[index];
                if (!string.Equals(a.NpcId, b.NpcId, StringComparison.Ordinal) || a.Tasks.Count != b.Tasks.Count)
                    return false;
                for (int task = 0; task < a.Tasks.Count; task++)
                {
                    if (!string.Equals(a.Tasks[task].TaskId, b.Tasks[task].TaskId, StringComparison.Ordinal) ||
                        a.Tasks[task].State != b.Tasks[task].State)
                        return false;
                }
            }

            return true;
        }

        private static bool SameIds(IReadOnlyList<string> left, IReadOnlyList<string> right)
        {
            if (left.Count != right.Count)
                return false;
            for (int index = 0; index < left.Count; index++)
            {
                if (!string.Equals(left[index], right[index], StringComparison.Ordinal))
                    return false;
            }

            return true;
        }

        /// <summary>
        /// The five lists a ledger stands for, each in ordinal id order.
        ///
        /// A quest that is queued or starting is in no list, as in native,
        /// where neither is saved. A quest that is ending is listed as
        /// current and in progress: native drops it from every saved list at
        /// that moment, which would lose it, and listing it as current lets
        /// native find the end again. The terminal lists are the history
        /// flags, so a repeatable quest keeps its entry after a rearm, and an
        /// id with both flags is listed as succeeded only (success wins).
        /// Removed NPCs and tasks at Unknown are left out.
        /// </summary>
        public static QuestLegacyLists Project(QuestLifecycleLedger ledger)
        {
            if (ledger == null)
                throw new ArgumentNullException(nameof(ledger));

            var active = new List<QuestLegacyActiveQuest>();
            var succeeded = new List<string>();
            var failed = new List<string>();
            var executed = new List<string>();
            QuestLifecycleRecord[] records = ledger.CopyRecords();
            for (int index = 0; index < records.Length; index++)
            {
                QuestLifecycleRecord record = records[index];
                if (IsListedAsCurrent(record.State))
                    active.Add(new QuestLegacyActiveQuest(record.QuestId, NativeQuestInProgress, record.StartTime));
                if (record.HasSucceeded)
                    succeeded.Add(record.QuestId);
                else if (record.HasFailed)
                    failed.Add(record.QuestId);
                if (record.Executed)
                    executed.Add(record.QuestId);
            }

            var npcs = new List<QuestLegacyNpc>();
            QuestNpcRecord[] npcRecords = ledger.CopyNpcs();
            for (int index = 0; index < npcRecords.Length; index++)
            {
                if (npcRecords[index].Membership != QuestNpcMembership.Met)
                    continue;

                var tasks = new List<QuestLegacyTask>();
                QuestTaskRecord[] taskRecords = ledger.CopyTasks(npcRecords[index].NpcId);
                for (int task = 0; task < taskRecords.Length; task++)
                {
                    int nativeState;
                    if (taskRecords[task].State != QuestTaskState.Unknown &&
                        QuestTaskPolicy.TryToNative(taskRecords[task].State, out nativeState))
                        tasks.Add(new QuestLegacyTask(taskRecords[task].TaskId, nativeState));
                }

                npcs.Add(new QuestLegacyNpc(npcRecords[index].NpcId, tasks.ToArray()));
            }

            return new QuestLegacyLists(
                active.ToArray(), succeeded.ToArray(), failed.ToArray(), executed.ToArray(), npcs.ToArray());
        }

        /// <summary>
        /// Which states appear in the current-quest list. Written as a full
        /// table so a new state is left out until someone decides.
        /// </summary>
        public static bool IsListedAsCurrent(QuestLifecycleState state)
        {
            switch (state)
            {
                case QuestLifecycleState.Active:
                case QuestLifecycleState.Ending:
                    return true;
                case QuestLifecycleState.Unstarted:
                case QuestLifecycleState.ReadyToStart:
                case QuestLifecycleState.Starting:
                case QuestLifecycleState.Succeeded:
                case QuestLifecycleState.Failed:
                    return false;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Finds or creates the plan for one id, refusing a bad id and an id
        /// that would be one quest more than the ledger holds.
        /// </summary>
        private static bool TryGetPlan(Dictionary<string, QuestPlan> plans, string questId, out QuestPlan plan)
        {
            plan = null;
            if (!QuestLedgerText.IsBoundedId(questId, QuestLifecycleLedger.MaxIdBytes))
                return false;
            if (plans.TryGetValue(questId, out plan))
                return true;
            if (plans.Count >= QuestLifecycleLedger.MaxQuests)
                return false;

            plan = new QuestPlan();
            plans.Add(questId, plan);
            return true;
        }
    }
}
