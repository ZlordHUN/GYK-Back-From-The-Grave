using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Where one quest is in its native life. Native QuestSystem spreads this
    /// over five lists, two of which are never saved; a single value per quest
    /// is what lets a host decide a transition once instead of letting every
    /// peer's lists drift. Zero is the refused value and is never stored.
    /// </summary>
    public enum QuestLifecycleState : byte
    {
        None = 0,
        Unstarted = 1,
        ReadyToStart = 2,
        Starting = 3,
        Active = 4,
        Ending = 5,
        Succeeded = 6,
        Failed = 7
    }

    /// <summary>
    /// The closed set of moves a quest can make. Start and end are split into
    /// a begin and a commit because native code runs scripts between them and
    /// a second player can arrive in that gap.
    /// </summary>
    public enum QuestLifecycleTransition : byte
    {
        None = 0,
        Qualify = 1,
        BeginStart = 2,
        CommitStart = 3,
        AbortStart = 4,
        BeginEnd = 5,
        CommitSuccess = 6,
        CommitFailure = 7,
        Rearm = 8,
        AdoptLegacy = 9,
        /// <summary>
        /// Withdraws an end whose initiator was released before it committed:
        /// Ending to Unstarted. Native never runs this; it is the host's rule for
        /// an abandoned end (decision Q5).
        /// </summary>
        AbortEnd = 10
    }

    /// <summary>How a quest ends, or is about to end. Zero means no outcome.</summary>
    public enum QuestLifecycleOutcome : byte
    {
        None = 0,
        Success = 1,
        Failure = 2
    }

    /// <summary>
    /// What an apply did. Only <see cref="Applied"/> changed the ledger; every
    /// other value leaves it byte for byte as it was.
    /// </summary>
    public enum QuestLifecycleResult : byte
    {
        None = 0,
        Applied = 1,
        ReplayedSameOperation = 2,
        AttachedToExisting = 3,
        StaleRevision = 4,
        IllegalTransition = 5,
        TerminalOneTime = 6,
        UnknownQuest = 7,
        CapacityExceeded = 8,
        Invalid = 9
    }

    /// <summary>
    /// Task progress in rank order, so a comparison of the byte values is the
    /// monotone rule. Native KnownNPC.TaskState.State numbers them Visible=0,
    /// Complete=1, Unknown=2, which is not a rank; the conversion lives in
    /// <see cref="QuestTaskPolicy"/> so nothing compares native numbers.
    /// </summary>
    public enum QuestTaskState : byte
    {
        None = 0,
        Unknown = 1,
        Visible = 2,
        Complete = 3
    }

    /// <summary>Whether an NPC is in the known list. Zero is the refused value.</summary>
    public enum QuestNpcMembership : byte
    {
        None = 0,
        Met = 1,
        Removed = 2
    }

    /// <summary>
    /// What a task or membership apply did. Only <see cref="Applied"/> changed
    /// the ledger.
    /// </summary>
    public enum QuestTaskResult : byte
    {
        None = 0,
        Applied = 1,
        ReplayedSameOperation = 2,
        Unchanged = 3,
        IgnoredRegression = 4,
        StaleRevision = 5,
        UnknownNpc = 6,
        CapacityExceeded = 7,
        Invalid = 8
    }

    /// <summary>
    /// The identity of the operation that caused a transition: the same three
    /// values ActorOperationMetadata exposes (actor, session epoch, operation
    /// id). It is copied here as plain numbers so this file links without the
    /// Operations types. All zero means "no operation", which only a legacy
    /// adoption or a task/membership apply may use; a partly filled reference
    /// is never valid.
    /// </summary>
    public readonly struct QuestOperationRef : IEquatable<QuestOperationRef>
    {
        public QuestOperationRef(ulong actorSteamId, ulong sessionEpoch, ulong operationId)
        {
            ActorSteamId = actorSteamId;
            SessionEpoch = sessionEpoch;
            OperationId = operationId;
        }

        public ulong ActorSteamId { get; }
        public ulong SessionEpoch { get; }
        public ulong OperationId { get; }

        public static QuestOperationRef Absent => default(QuestOperationRef);

        public bool IsAbsent => ActorSteamId == 0UL && SessionEpoch == 0UL && OperationId == 0UL;
        public bool IsPresent => ActorSteamId != 0UL && SessionEpoch != 0UL && OperationId != 0UL;
        public bool IsWellFormed => IsAbsent || IsPresent;

        public bool Equals(QuestOperationRef other)
        {
            return ActorSteamId == other.ActorSteamId &&
                SessionEpoch == other.SessionEpoch &&
                OperationId == other.OperationId;
        }

        public override bool Equals(object obj)
        {
            return obj is QuestOperationRef other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = ActorSteamId.GetHashCode();
                hash = (hash * 397) ^ SessionEpoch.GetHashCode();
                hash = (hash * 397) ^ OperationId.GetHashCode();
                return hash;
            }
        }

        public static bool operator ==(QuestOperationRef left, QuestOperationRef right)
        {
            return left.Equals(right);
        }

        public static bool operator !=(QuestOperationRef left, QuestOperationRef right)
        {
            return !left.Equals(right);
        }
    }

    /// <summary>
    /// The id rule shared by quests, NPCs and tasks: present, well-formed
    /// UTF-16 and at most a fixed number of UTF-8 bytes. It is checked without
    /// encoding so a refused id allocates nothing.
    /// </summary>
    internal static class QuestLedgerText
    {
        internal static bool IsBoundedId(string value, int maxUtf8Bytes)
        {
            if (string.IsNullOrEmpty(value) || value.Length > maxUtf8Bytes)
                return false;

            int bytes = 0;
            for (int index = 0; index < value.Length; index++)
            {
                char unit = value[index];
                if (unit < 0x80)
                {
                    bytes += 1;
                }
                else if (unit < 0x800)
                {
                    bytes += 2;
                }
                else if (char.IsHighSurrogate(unit))
                {
                    if (index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1]))
                        return false;
                    bytes += 4;
                    index++;
                }
                else if (char.IsLowSurrogate(unit))
                {
                    return false;
                }
                else
                {
                    bytes += 3;
                }

                if (bytes > maxUtf8Bytes)
                    return false;
            }

            return true;
        }
    }

    /// <summary>
    /// The legal moves, written as tables so a missing case is a refusal
    /// instead of an accident. They mirror native QuestSystem: CheckKeyQuests
    /// queues a qualified quest, ProcessNextStartingQuest or a direct start
    /// begins it, OnQuestStart marks it executed, CheckQuestsState or
    /// ForceQuestEnd begins the end, OnQuestSucceed/OnQuestFailed commit it,
    /// and IsQuestInUse lets only a repeatable quest run again.
    /// </summary>
    public static class QuestLifecyclePolicy
    {
        public static bool IsDefined(QuestLifecycleState state)
        {
            switch (state)
            {
                case QuestLifecycleState.Unstarted:
                case QuestLifecycleState.ReadyToStart:
                case QuestLifecycleState.Starting:
                case QuestLifecycleState.Active:
                case QuestLifecycleState.Ending:
                case QuestLifecycleState.Succeeded:
                case QuestLifecycleState.Failed:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsDefined(QuestLifecycleTransition transition)
        {
            switch (transition)
            {
                case QuestLifecycleTransition.Qualify:
                case QuestLifecycleTransition.BeginStart:
                case QuestLifecycleTransition.CommitStart:
                case QuestLifecycleTransition.AbortStart:
                case QuestLifecycleTransition.BeginEnd:
                case QuestLifecycleTransition.CommitSuccess:
                case QuestLifecycleTransition.CommitFailure:
                case QuestLifecycleTransition.Rearm:
                case QuestLifecycleTransition.AdoptLegacy:
                case QuestLifecycleTransition.AbortEnd:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Unlike the other sets, "no outcome" is a defined value here.</summary>
        public static bool IsDefined(QuestLifecycleOutcome outcome)
        {
            switch (outcome)
            {
                case QuestLifecycleOutcome.None:
                case QuestLifecycleOutcome.Success:
                case QuestLifecycleOutcome.Failure:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsTerminal(QuestLifecycleState state)
        {
            return state == QuestLifecycleState.Succeeded || state == QuestLifecycleState.Failed;
        }

        /// <summary>A start exists or has existed in this instance.</summary>
        public static bool IsStartingOrLater(QuestLifecycleState state)
        {
            return state == QuestLifecycleState.Starting || IsActiveOrLater(state);
        }

        /// <summary>The start was committed in this instance.</summary>
        public static bool IsActiveOrLater(QuestLifecycleState state)
        {
            return state == QuestLifecycleState.Active || IsEndingOrLater(state);
        }

        /// <summary>An end exists or has been committed in this instance.</summary>
        public static bool IsEndingOrLater(QuestLifecycleState state)
        {
            return state == QuestLifecycleState.Ending || IsTerminal(state);
        }

        /// <summary>
        /// Whether any form of the transition may leave the state. A one-time
        /// quest never leaves a terminal state, matching the one_time_quest
        /// clause of native IsQuestInUse; a repeatable quest leaves it only by
        /// an explicit rearm or by adopting a host snapshot that shows a new
        /// instance.
        /// </summary>
        public static bool IsLegal(QuestLifecycleState state, QuestLifecycleTransition transition, bool oneTime)
        {
            switch (state)
            {
                case QuestLifecycleState.Unstarted:
                    switch (transition)
                    {
                        case QuestLifecycleTransition.Qualify:
                        case QuestLifecycleTransition.BeginStart:
                        case QuestLifecycleTransition.AdoptLegacy:
                            return true;
                        default:
                            return false;
                    }
                case QuestLifecycleState.ReadyToStart:
                    switch (transition)
                    {
                        case QuestLifecycleTransition.BeginStart:
                        case QuestLifecycleTransition.AbortStart:
                        case QuestLifecycleTransition.AdoptLegacy:
                            return true;
                        default:
                            return false;
                    }
                case QuestLifecycleState.Starting:
                    switch (transition)
                    {
                        case QuestLifecycleTransition.CommitStart:
                        case QuestLifecycleTransition.AbortStart:
                        case QuestLifecycleTransition.AdoptLegacy:
                            return true;
                        default:
                            return false;
                    }
                case QuestLifecycleState.Active:
                    switch (transition)
                    {
                        case QuestLifecycleTransition.BeginEnd:
                        case QuestLifecycleTransition.AdoptLegacy:
                            return true;
                        default:
                            return false;
                    }
                case QuestLifecycleState.Ending:
                    switch (transition)
                    {
                        case QuestLifecycleTransition.CommitSuccess:
                        case QuestLifecycleTransition.CommitFailure:
                        case QuestLifecycleTransition.AbortEnd:
                        case QuestLifecycleTransition.AdoptLegacy:
                            return true;
                        default:
                            return false;
                    }
                case QuestLifecycleState.Succeeded:
                case QuestLifecycleState.Failed:
                    switch (transition)
                    {
                        case QuestLifecycleTransition.Rearm:
                        case QuestLifecycleTransition.AdoptLegacy:
                            return !oneTime;
                        default:
                            return false;
                    }
                default:
                    return false;
            }
        }

        /// <summary>
        /// The state a legacy adoption asks for: a snapshot that lists the
        /// quest as current carries no outcome, one that lists it as succeeded
        /// or failed carries that outcome.
        /// </summary>
        public static QuestLifecycleState GetAdoptionTarget(QuestLifecycleOutcome outcome)
        {
            switch (outcome)
            {
                case QuestLifecycleOutcome.None:
                    return QuestLifecycleState.Active;
                case QuestLifecycleOutcome.Success:
                    return QuestLifecycleState.Succeeded;
                case QuestLifecycleOutcome.Failure:
                    return QuestLifecycleState.Failed;
                default:
                    return QuestLifecycleState.None;
            }
        }

        /// <summary>
        /// The state a legal transition leads to. The outcome matters only to
        /// an adoption, which may move forward (never back, and never onto the
        /// state it is already in) and may show a repeatable quest's next
        /// instance. False leaves <paramref name="next"/> at the refused value.
        /// </summary>
        public static bool TryGetNextState(
            QuestLifecycleState state,
            QuestLifecycleTransition transition,
            QuestLifecycleOutcome outcome,
            bool oneTime,
            out QuestLifecycleState next)
        {
            next = QuestLifecycleState.None;
            if (!IsLegal(state, transition, oneTime))
                return false;

            switch (transition)
            {
                case QuestLifecycleTransition.Qualify:
                    next = QuestLifecycleState.ReadyToStart;
                    return true;
                case QuestLifecycleTransition.BeginStart:
                    next = QuestLifecycleState.Starting;
                    return true;
                case QuestLifecycleTransition.CommitStart:
                    next = QuestLifecycleState.Active;
                    return true;
                case QuestLifecycleTransition.AbortStart:
                case QuestLifecycleTransition.AbortEnd:
                case QuestLifecycleTransition.Rearm:
                    next = QuestLifecycleState.Unstarted;
                    return true;
                case QuestLifecycleTransition.BeginEnd:
                    next = QuestLifecycleState.Ending;
                    return true;
                case QuestLifecycleTransition.CommitSuccess:
                    next = QuestLifecycleState.Succeeded;
                    return true;
                case QuestLifecycleTransition.CommitFailure:
                    next = QuestLifecycleState.Failed;
                    return true;
                case QuestLifecycleTransition.AdoptLegacy:
                    QuestLifecycleState target = GetAdoptionTarget(outcome);
                    if (target == QuestLifecycleState.None || target == state)
                        return false;
                    if (target == QuestLifecycleState.Active && IsActiveOrLater(state) && !IsTerminal(state))
                        return false;
                    next = target;
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Whether a request has the shape its transition needs, before any
        /// stored state is read. Every move with an exactly-once side effect
        /// must name its operation; only a legacy adoption may arrive without
        /// one, because today's snapshot has none to give. An outcome or start
        /// time on a transition that does not record it is refused instead of
        /// ignored, so a caller cannot believe it was stored.
        /// </summary>
        public static bool IsRequestWellFormed(
            QuestLifecycleTransition transition,
            QuestOperationRef operation,
            QuestLifecycleOutcome outcome,
            long startTime)
        {
            switch (transition)
            {
                case QuestLifecycleTransition.Qualify:
                case QuestLifecycleTransition.BeginStart:
                case QuestLifecycleTransition.AbortStart:
                case QuestLifecycleTransition.AbortEnd:
                case QuestLifecycleTransition.Rearm:
                    return operation.IsPresent && outcome == QuestLifecycleOutcome.None && startTime == 0L;
                case QuestLifecycleTransition.CommitStart:
                    return operation.IsPresent && outcome == QuestLifecycleOutcome.None;
                case QuestLifecycleTransition.BeginEnd:
                    return operation.IsPresent && startTime == 0L &&
                        (outcome == QuestLifecycleOutcome.Success || outcome == QuestLifecycleOutcome.Failure);
                case QuestLifecycleTransition.CommitSuccess:
                    return operation.IsPresent && startTime == 0L &&
                        (outcome == QuestLifecycleOutcome.None || outcome == QuestLifecycleOutcome.Success);
                case QuestLifecycleTransition.CommitFailure:
                    return operation.IsPresent && startTime == 0L &&
                        (outcome == QuestLifecycleOutcome.None || outcome == QuestLifecycleOutcome.Failure);
                case QuestLifecycleTransition.AdoptLegacy:
                    return operation.IsWellFormed && IsDefined(outcome) &&
                        (outcome == QuestLifecycleOutcome.None || startTime == 0L);
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// The task rank rule and the conversion to and from the native numbering.
    /// Rank only rises: Unknown, then Visible, then Complete, matching the
    /// guard in native GameSave.SetTaskState and the mod's remote handler.
    /// </summary>
    public static class QuestTaskPolicy
    {
        public const int NativeVisible = 0;
        public const int NativeComplete = 1;
        public const int NativeUnknown = 2;

        public static bool IsDefined(QuestTaskState state)
        {
            switch (state)
            {
                case QuestTaskState.Unknown:
                case QuestTaskState.Visible:
                case QuestTaskState.Complete:
                    return true;
                default:
                    return false;
            }
        }

        public static bool IsDefined(QuestNpcMembership membership)
        {
            return membership == QuestNpcMembership.Met || membership == QuestNpcMembership.Removed;
        }

        /// <summary>Zero for an undefined state, so it can never outrank a real one.</summary>
        public static int GetRank(QuestTaskState state)
        {
            switch (state)
            {
                case QuestTaskState.Unknown:
                    return 1;
                case QuestTaskState.Visible:
                    return 2;
                case QuestTaskState.Complete:
                    return 3;
                default:
                    return 0;
            }
        }

        public static bool TryFromNative(int nativeValue, out QuestTaskState state)
        {
            switch (nativeValue)
            {
                case NativeVisible:
                    state = QuestTaskState.Visible;
                    return true;
                case NativeComplete:
                    state = QuestTaskState.Complete;
                    return true;
                case NativeUnknown:
                    state = QuestTaskState.Unknown;
                    return true;
                default:
                    state = QuestTaskState.None;
                    return false;
            }
        }

        public static bool TryToNative(QuestTaskState state, out int nativeValue)
        {
            switch (state)
            {
                case QuestTaskState.Visible:
                    nativeValue = NativeVisible;
                    return true;
                case QuestTaskState.Complete:
                    nativeValue = NativeComplete;
                    return true;
                case QuestTaskState.Unknown:
                    nativeValue = NativeUnknown;
                    return true;
                default:
                    nativeValue = -1;
                    return false;
            }
        }
    }

    /// <summary>
    /// One quest's whole state at one revision. It is immutable: a transition
    /// replaces the record, so a caller holding an old one can compare it with
    /// the stored one and never sees a half-applied change. The two operation
    /// fields are what make a start and a completion exactly-once: they name
    /// the single operation that owns each in the current instance.
    /// </summary>
    public sealed class QuestLifecycleRecord
    {
        private QuestLifecycleRecord(
            string questId,
            QuestLifecycleState state,
            ulong revision,
            bool oneTime,
            bool executed,
            QuestOperationRef startOperation,
            QuestOperationRef completionOperation,
            QuestLifecycleOutcome pendingOutcome,
            long startTime,
            uint completions,
            bool hasSucceeded,
            bool hasFailed)
        {
            QuestId = questId;
            State = state;
            Revision = revision;
            OneTime = oneTime;
            Executed = executed;
            StartOperation = startOperation;
            CompletionOperation = completionOperation;
            PendingOutcome = pendingOutcome;
            StartTime = startTime;
            Completions = completions;
            HasSucceeded = hasSucceeded;
            HasFailed = hasFailed;
        }

        public string QuestId { get; }
        public QuestLifecycleState State { get; }

        /// <summary>Starts at one and rises by one for every applied transition.</summary>
        public ulong Revision { get; }

        /// <summary>Native QuestDefinition.one_time_quest, fixed when the quest is declared.</summary>
        public bool OneTime { get; }

        /// <summary>Native _executed_quests membership; never cleared once set.</summary>
        public bool Executed { get; }

        /// <summary>The operation that owns the start of the current instance.</summary>
        public QuestOperationRef StartOperation { get; }

        /// <summary>The operation that owns the end of the current instance.</summary>
        public QuestOperationRef CompletionOperation { get; }

        /// <summary>The outcome fixed when the end began; set only while ending.</summary>
        public QuestLifecycleOutcome PendingOutcome { get; }

        /// <summary>Native QuestState.start_time of the current instance.</summary>
        public long StartTime { get; }

        /// <summary>How many instances reached a terminal state.</summary>
        public uint Completions { get; }

        /// <summary>
        /// Whether any instance succeeded: native _succed_quests membership,
        /// which a repeatable quest keeps after it is rearmed.
        /// </summary>
        public bool HasSucceeded { get; }

        /// <summary>Whether any instance failed: native _failed_quests membership.</summary>
        public bool HasFailed { get; }

        /// <summary>
        /// Builds a record from stored values, refusing any combination no
        /// sequence of transitions can produce. A decoder or a restore must go
        /// through here so a damaged or forged record cannot enter a ledger.
        /// </summary>
        public static bool TryCreate(
            string questId,
            QuestLifecycleState state,
            ulong revision,
            bool oneTime,
            bool executed,
            QuestOperationRef startOperation,
            QuestOperationRef completionOperation,
            QuestLifecycleOutcome pendingOutcome,
            long startTime,
            uint completions,
            bool hasSucceeded,
            bool hasFailed,
            out QuestLifecycleRecord record)
        {
            record = null;
            if (!QuestLedgerText.IsBoundedId(questId, QuestLifecycleLedger.MaxIdBytes) ||
                !QuestLifecyclePolicy.IsDefined(state) ||
                !QuestLifecyclePolicy.IsDefined(pendingOutcome) ||
                revision == 0UL ||
                !startOperation.IsWellFormed ||
                !completionOperation.IsWellFormed)
                return false;

            bool terminal = QuestLifecyclePolicy.IsTerminal(state);
            bool activeOrLater = QuestLifecyclePolicy.IsActiveOrLater(state);
            bool endingOrLater = QuestLifecyclePolicy.IsEndingOrLater(state);

            // The pending outcome exists exactly while the end is in progress.
            if ((pendingOutcome != QuestLifecycleOutcome.None) != (state == QuestLifecycleState.Ending))
                return false;
            // A committed start always marked the quest executed.
            if (activeOrLater && !executed)
                return false;
            // A start is owned only from the moment it begins, and a start in
            // progress always has an owner.
            if (!QuestLifecyclePolicy.IsStartingOrLater(state) && !startOperation.IsAbsent)
                return false;
            if (state == QuestLifecycleState.Starting && !startOperation.IsPresent)
                return false;
            if (!endingOrLater && !completionOperation.IsAbsent)
                return false;
            if (state == QuestLifecycleState.Ending && !completionOperation.IsPresent)
                return false;
            if (!activeOrLater && startTime != 0L)
                return false;
            // The history flags and the completion count describe the same
            // events and must agree.
            if (state == QuestLifecycleState.Succeeded && !hasSucceeded)
                return false;
            if (state == QuestLifecycleState.Failed && !hasFailed)
                return false;
            uint minimumCompletions = (hasSucceeded ? 1u : 0u) + (hasFailed ? 1u : 0u);
            if (completions < minimumCompletions || (minimumCompletions == 0u && completions != 0u))
                return false;
            // Native execution is monotone across repeats: every completion in
            // the history implies that the quest was executed at least once.
            // Legacy executed-only records remain valid because they have no
            // completion history to contradict.
            if (!executed && (completions != 0u || hasSucceeded || hasFailed))
                return false;
            // A one-time quest completes at most once and then stays terminal.
            if (oneTime && (completions > 1u || (completions == 1u && !terminal)))
                return false;

            record = new QuestLifecycleRecord(
                questId, state, revision, oneTime, executed, startOperation, completionOperation,
                pendingOutcome, startTime, completions, hasSucceeded, hasFailed);
            return true;
        }

        /// <summary>The record a declared quest starts with.</summary>
        internal static QuestLifecycleRecord CreateDeclared(string questId, bool oneTime)
        {
            return new QuestLifecycleRecord(
                questId, QuestLifecycleState.Unstarted, 1UL, oneTime, false,
                QuestOperationRef.Absent, QuestOperationRef.Absent,
                QuestLifecycleOutcome.None, 0L, 0u, false, false);
        }

        /// <summary>
        /// The successor of this record after one validated transition. The
        /// ledger calls it only after every check has passed.
        /// </summary>
        internal QuestLifecycleRecord Next(
            QuestLifecycleState state,
            bool executed,
            QuestOperationRef startOperation,
            QuestOperationRef completionOperation,
            QuestLifecycleOutcome pendingOutcome,
            long startTime,
            uint completions,
            bool hasSucceeded,
            bool hasFailed)
        {
            return new QuestLifecycleRecord(
                QuestId, state, Revision + 1UL, OneTime, executed, startOperation, completionOperation,
                pendingOutcome, startTime, completions, hasSucceeded, hasFailed);
        }

        /// <summary>Field-by-field equality, for callers comparing two views of one quest.</summary>
        public bool ContentEquals(QuestLifecycleRecord other)
        {
            return other != null &&
                string.Equals(QuestId, other.QuestId, StringComparison.Ordinal) &&
                State == other.State &&
                Revision == other.Revision &&
                OneTime == other.OneTime &&
                Executed == other.Executed &&
                StartOperation == other.StartOperation &&
                CompletionOperation == other.CompletionOperation &&
                PendingOutcome == other.PendingOutcome &&
                StartTime == other.StartTime &&
                Completions == other.Completions &&
                HasSucceeded == other.HasSucceeded &&
                HasFailed == other.HasFailed;
        }
    }

    /// <summary>
    /// One NPC's place in the known list at one revision. A removed NPC keeps
    /// its row as a tombstone so the revision keeps rising across a removal
    /// and a later meeting, and an old request can never match a new instance.
    /// </summary>
    public sealed class QuestNpcRecord
    {
        private QuestNpcRecord(string npcId, QuestNpcMembership membership, ulong revision, QuestOperationRef lastOperation)
        {
            NpcId = npcId;
            Membership = membership;
            Revision = revision;
            LastOperation = lastOperation;
        }

        public string NpcId { get; }
        public QuestNpcMembership Membership { get; }
        public ulong Revision { get; }
        public QuestOperationRef LastOperation { get; }

        public static bool TryCreate(
            string npcId,
            QuestNpcMembership membership,
            ulong revision,
            QuestOperationRef lastOperation,
            out QuestNpcRecord record)
        {
            record = null;
            if (!QuestLedgerText.IsBoundedId(npcId, QuestLifecycleLedger.MaxIdBytes) ||
                !QuestTaskPolicy.IsDefined(membership) ||
                revision == 0UL ||
                !lastOperation.IsWellFormed)
                return false;
            // A row is created by a meeting, so a removal is at least its second revision.
            if (membership == QuestNpcMembership.Removed && revision < 2UL)
                return false;

            record = new QuestNpcRecord(npcId, membership, revision, lastOperation);
            return true;
        }

        internal static QuestNpcRecord Create(
            string npcId, QuestNpcMembership membership, ulong revision, QuestOperationRef lastOperation)
        {
            return new QuestNpcRecord(npcId, membership, revision, lastOperation);
        }

        public bool ContentEquals(QuestNpcRecord other)
        {
            return other != null &&
                string.Equals(NpcId, other.NpcId, StringComparison.Ordinal) &&
                Membership == other.Membership &&
                Revision == other.Revision &&
                LastOperation == other.LastOperation;
        }
    }

    /// <summary>
    /// One task's rank at one revision. A row exists only once a task was
    /// raised above Unknown; it returns to Unknown only when its NPC is
    /// removed, and keeps its revision rising when that happens.
    /// </summary>
    public sealed class QuestTaskRecord
    {
        private QuestTaskRecord(
            string npcId, string taskId, QuestTaskState state, ulong revision, QuestOperationRef lastOperation)
        {
            NpcId = npcId;
            TaskId = taskId;
            State = state;
            Revision = revision;
            LastOperation = lastOperation;
        }

        public string NpcId { get; }
        public string TaskId { get; }
        public QuestTaskState State { get; }
        public ulong Revision { get; }
        public QuestOperationRef LastOperation { get; }

        public static bool TryCreate(
            string npcId,
            string taskId,
            QuestTaskState state,
            ulong revision,
            QuestOperationRef lastOperation,
            out QuestTaskRecord record)
        {
            record = null;
            if (!QuestLedgerText.IsBoundedId(npcId, QuestLifecycleLedger.MaxIdBytes) ||
                !QuestLedgerText.IsBoundedId(taskId, QuestLifecycleLedger.MaxIdBytes) ||
                !QuestTaskPolicy.IsDefined(state) ||
                revision == 0UL ||
                !lastOperation.IsWellFormed)
                return false;
            // A row is created above Unknown, so Unknown is at least its second revision.
            if (state == QuestTaskState.Unknown && revision < 2UL)
                return false;

            record = new QuestTaskRecord(npcId, taskId, state, revision, lastOperation);
            return true;
        }

        internal static QuestTaskRecord Create(
            string npcId, string taskId, QuestTaskState state, ulong revision, QuestOperationRef lastOperation)
        {
            return new QuestTaskRecord(npcId, taskId, state, revision, lastOperation);
        }

        public bool ContentEquals(QuestTaskRecord other)
        {
            return other != null &&
                string.Equals(NpcId, other.NpcId, StringComparison.Ordinal) &&
                string.Equals(TaskId, other.TaskId, StringComparison.Ordinal) &&
                State == other.State &&
                Revision == other.Revision &&
                LastOperation == other.LastOperation;
        }
    }

    /// <summary>
    /// The revisioned quest, task and known-NPC state of one campaign, changed
    /// only through validated, operation-keyed applies.
    ///
    /// Why it exists: today every peer's native QuestSystem decides its own
    /// transitions and broadcasts the result, so two players can each run a
    /// start or a completion before the other's message arrives. Here a second
    /// start or end of the same instance does not run again: it is told it has
    /// attached to the one that exists, and a replay of the owning operation
    /// is answered from the stored record.
    ///
    /// Every check runs before any field changes. The ledger is bounded, reads
    /// no clock and starts no thread. It is NOT wired: nothing in the running
    /// mod constructs it, and who may call it (the authenticated actor, the
    /// active session) is decided by the host command path, not here.
    /// </summary>
    public sealed class QuestLifecycleLedger
    {
        /// <summary>Same bound as QuestSnapshotCodec.MaxStringsPerList.</summary>
        public const int MaxQuests = 4096;

        /// <summary>Same bound as QuestSnapshotCodec.MaxStringBytes, in UTF-8 bytes.</summary>
        public const int MaxIdBytes = 1024;

        /// <summary>Same bound as QuestSnapshotCodec.MaxNpcs; tombstones count.</summary>
        public const int MaxNpcs = 256;

        /// <summary>Same bound as QuestSnapshotCodec.MaxTasksPerNpc; tombstones count.</summary>
        public const int MaxTasksPerNpc = 128;

        private sealed class NpcEntry
        {
            internal QuestNpcRecord Record;
            internal readonly Dictionary<string, QuestTaskRecord> Tasks =
                new Dictionary<string, QuestTaskRecord>(StringComparer.Ordinal);
        }

        private readonly Dictionary<string, QuestLifecycleRecord> quests =
            new Dictionary<string, QuestLifecycleRecord>(StringComparer.Ordinal);
        private readonly Dictionary<string, NpcEntry> npcs =
            new Dictionary<string, NpcEntry>(StringComparer.Ordinal);

        public QuestLifecycleLedger()
        {
        }

        /// <summary>Rises by one for every applied change of any kind.</summary>
        public ulong LedgerRevision { get; private set; }

        public int Count => quests.Count;
        public int NpcCount => npcs.Count;

        /// <summary>
        /// Rebuilds a ledger from stored records at an exact ledger revision,
        /// all or nothing. Each record already passed its own TryCreate; this
        /// adds the checks that span records: the bounds, unique ids, a task's
        /// NPC must exist, and a removed NPC holds only tombstoned tasks.
        /// </summary>
        public static bool TryRestore(
            ulong ledgerRevision,
            IReadOnlyList<QuestLifecycleRecord> questRecords,
            IReadOnlyList<QuestNpcRecord> npcRecords,
            IReadOnlyList<QuestTaskRecord> taskRecords,
            out QuestLifecycleLedger ledger)
        {
            ledger = null;
            if (questRecords == null || npcRecords == null || taskRecords == null ||
                questRecords.Count > MaxQuests || npcRecords.Count > MaxNpcs ||
                taskRecords.Count > MaxNpcs * MaxTasksPerNpc)
                return false;

            var restored = new QuestLifecycleLedger();
            for (int index = 0; index < questRecords.Count; index++)
            {
                QuestLifecycleRecord record = questRecords[index];
                if (record == null || restored.quests.ContainsKey(record.QuestId))
                    return false;
                restored.quests.Add(record.QuestId, record);
            }

            for (int index = 0; index < npcRecords.Count; index++)
            {
                QuestNpcRecord record = npcRecords[index];
                if (record == null || restored.npcs.ContainsKey(record.NpcId))
                    return false;
                restored.npcs.Add(record.NpcId, new NpcEntry { Record = record });
            }

            for (int index = 0; index < taskRecords.Count; index++)
            {
                QuestTaskRecord record = taskRecords[index];
                NpcEntry entry;
                if (record == null || !restored.npcs.TryGetValue(record.NpcId, out entry) ||
                    entry.Tasks.ContainsKey(record.TaskId) || entry.Tasks.Count >= MaxTasksPerNpc)
                    return false;
                if (entry.Record.Membership == QuestNpcMembership.Removed && record.State != QuestTaskState.Unknown)
                    return false;
                entry.Tasks.Add(record.TaskId, record);
            }

            restored.LedgerRevision = ledgerRevision;
            ledger = restored;
            return true;
        }

        /// <summary>
        /// Registers a quest the local definition data knows. This is the only
        /// way a quest row appears: an apply never creates one, so an id a peer
        /// invented is refused as unknown instead of growing the table.
        /// </summary>
        public QuestLifecycleResult Declare(string questId, bool oneTime, out QuestLifecycleRecord record)
        {
            record = null;
            if (!QuestLedgerText.IsBoundedId(questId, MaxIdBytes))
                return QuestLifecycleResult.Invalid;

            QuestLifecycleRecord existing;
            if (quests.TryGetValue(questId, out existing))
            {
                record = existing;
                return existing.OneTime == oneTime
                    ? QuestLifecycleResult.AttachedToExisting
                    : QuestLifecycleResult.Invalid;
            }

            if (quests.Count >= MaxQuests || LedgerRevision == ulong.MaxValue)
                return QuestLifecycleResult.CapacityExceeded;

            record = QuestLifecycleRecord.CreateDeclared(questId, oneTime);
            quests.Add(questId, record);
            LedgerRevision++;
            return QuestLifecycleResult.Applied;
        }

        public bool TryGet(string questId, out QuestLifecycleRecord record)
        {
            record = null;
            return questId != null && quests.TryGetValue(questId, out record);
        }

        /// <summary>Every quest record in ordinal id order, so two equal ledgers list identically.</summary>
        public QuestLifecycleRecord[] CopyRecords()
        {
            var result = new QuestLifecycleRecord[quests.Count];
            quests.Values.CopyTo(result, 0);
            Array.Sort(result, (left, right) => string.CompareOrdinal(left.QuestId, right.QuestId));
            return result;
        }

        /// <summary>
        /// Applies one transition to one quest, or explains why not.
        ///
        /// The order of the answers is the contract. A request is shaped
        /// correctly or it is Invalid; the quest is declared or it is
        /// UnknownQuest; the owning operation repeating its own step gets
        /// ReplayedSameOperation; another operation starting or ending an
        /// instance that already has a start or an end gets AttachedToExisting;
        /// only then is the expected revision compared, so a late duplicate is
        /// told what happened instead of merely that it is stale. From the
        /// lookup onward <paramref name="record"/> is the stored record.
        /// </summary>
        public QuestLifecycleResult Apply(
            string questId,
            QuestLifecycleTransition transition,
            ulong expectedQuestRevision,
            QuestOperationRef operation,
            QuestLifecycleOutcome outcome,
            long startTime,
            out QuestLifecycleRecord record)
        {
            record = null;
            if (!QuestLedgerText.IsBoundedId(questId, MaxIdBytes) ||
                expectedQuestRevision == 0UL ||
                !QuestLifecyclePolicy.IsRequestWellFormed(transition, operation, outcome, startTime))
                return QuestLifecycleResult.Invalid;

            QuestLifecycleRecord current;
            if (!quests.TryGetValue(questId, out current))
                return QuestLifecycleResult.UnknownQuest;
            record = current;

            QuestLifecycleState state = current.State;
            bool terminal = QuestLifecyclePolicy.IsTerminal(state);

            // 1. The owning operation repeating a step it already made. The
            //    same operation id with different content is not a replay.
            if (operation.IsPresent)
            {
                switch (transition)
                {
                    case QuestLifecycleTransition.BeginStart:
                        if (current.StartOperation == operation && QuestLifecyclePolicy.IsStartingOrLater(state))
                            return QuestLifecycleResult.ReplayedSameOperation;
                        break;
                    case QuestLifecycleTransition.CommitStart:
                        if (current.StartOperation == operation && QuestLifecyclePolicy.IsActiveOrLater(state))
                            return startTime == current.StartTime
                                ? QuestLifecycleResult.ReplayedSameOperation
                                : QuestLifecycleResult.Invalid;
                        break;
                    case QuestLifecycleTransition.BeginEnd:
                        if (current.CompletionOperation == operation && QuestLifecyclePolicy.IsEndingOrLater(state))
                            return outcome == GetInstanceOutcome(current)
                                ? QuestLifecycleResult.ReplayedSameOperation
                                : QuestLifecycleResult.Invalid;
                        break;
                    case QuestLifecycleTransition.CommitSuccess:
                        if (current.CompletionOperation == operation && state == QuestLifecycleState.Succeeded)
                            return QuestLifecycleResult.ReplayedSameOperation;
                        break;
                    case QuestLifecycleTransition.CommitFailure:
                        if (current.CompletionOperation == operation && state == QuestLifecycleState.Failed)
                            return QuestLifecycleResult.ReplayedSameOperation;
                        break;
                }
            }

            // 2. Someone else already started or ended this instance, or the
            //    snapshot shows what is already stored: observe it, change nothing.
            if (transition == QuestLifecycleTransition.BeginStart &&
                QuestLifecyclePolicy.IsStartingOrLater(state) && (!terminal || current.OneTime))
                return QuestLifecycleResult.AttachedToExisting;
            if (transition == QuestLifecycleTransition.BeginEnd && QuestLifecyclePolicy.IsEndingOrLater(state))
                return QuestLifecycleResult.AttachedToExisting;
            if (transition == QuestLifecycleTransition.AdoptLegacy &&
                QuestLifecyclePolicy.GetAdoptionTarget(outcome) == state)
                return QuestLifecycleResult.AttachedToExisting;

            // 3. Everything else must have been decided against the current record.
            if (expectedQuestRevision != current.Revision)
                return QuestLifecycleResult.StaleRevision;

            // 4. The move itself.
            QuestLifecycleResult refused = terminal && current.OneTime
                ? QuestLifecycleResult.TerminalOneTime
                : QuestLifecycleResult.IllegalTransition;
            QuestLifecycleState next;
            if (!QuestLifecyclePolicy.TryGetNextState(state, transition, outcome, current.OneTime, out next))
                return refused;

            // Native IsReadyToStart never queues a one-time quest that was executed.
            if (transition == QuestLifecycleTransition.Qualify && current.OneTime && current.Executed)
                return QuestLifecycleResult.TerminalOneTime;

            // Only the operation that began a start or an end may finish or
            // withdraw it, and an end commits the outcome it began with.
            if ((transition == QuestLifecycleTransition.CommitStart ||
                    (transition == QuestLifecycleTransition.AbortStart && state == QuestLifecycleState.Starting)) &&
                current.StartOperation != operation)
                return QuestLifecycleResult.IllegalTransition;
            if (transition == QuestLifecycleTransition.AbortEnd &&
                (state != QuestLifecycleState.Ending || current.CompletionOperation != operation))
                return QuestLifecycleResult.IllegalTransition;
            if (transition == QuestLifecycleTransition.CommitSuccess &&
                (current.CompletionOperation != operation || current.PendingOutcome != QuestLifecycleOutcome.Success))
                return QuestLifecycleResult.IllegalTransition;
            if (transition == QuestLifecycleTransition.CommitFailure &&
                (current.CompletionOperation != operation || current.PendingOutcome != QuestLifecycleOutcome.Failure))
                return QuestLifecycleResult.IllegalTransition;

            // 5. Counters that cannot rise any further refuse instead of wrapping.
            bool completes = QuestLifecyclePolicy.IsTerminal(next);
            if (current.Revision == ulong.MaxValue || LedgerRevision == ulong.MaxValue ||
                (completes && current.Completions == uint.MaxValue))
                return QuestLifecycleResult.CapacityExceeded;

            // 6. Nothing below can fail.
            bool executed = current.Executed;
            QuestOperationRef startOperation = current.StartOperation;
            QuestOperationRef completionOperation = current.CompletionOperation;
            QuestLifecycleOutcome pendingOutcome = QuestLifecycleOutcome.None;
            long recordedStartTime = current.StartTime;
            switch (transition)
            {
                case QuestLifecycleTransition.BeginStart:
                    startOperation = operation;
                    break;
                case QuestLifecycleTransition.CommitStart:
                    executed = true;
                    recordedStartTime = startTime;
                    break;
                case QuestLifecycleTransition.AbortStart:
                    startOperation = QuestOperationRef.Absent;
                    recordedStartTime = 0L;
                    break;
                case QuestLifecycleTransition.AbortEnd:
                    startOperation = QuestOperationRef.Absent;
                    completionOperation = QuestOperationRef.Absent;
                    recordedStartTime = 0L;
                    break;
                case QuestLifecycleTransition.BeginEnd:
                    completionOperation = operation;
                    pendingOutcome = outcome;
                    break;
                case QuestLifecycleTransition.Rearm:
                    startOperation = QuestOperationRef.Absent;
                    completionOperation = QuestOperationRef.Absent;
                    recordedStartTime = 0L;
                    break;
                case QuestLifecycleTransition.AdoptLegacy:
                    // The snapshot is the host's statement of the result, so it
                    // replaces whoever owned a start or an end in progress.
                    executed = true;
                    if (next == QuestLifecycleState.Active)
                    {
                        startOperation = operation;
                        completionOperation = QuestOperationRef.Absent;
                        recordedStartTime = startTime;
                    }
                    else
                    {
                        if (!QuestLifecyclePolicy.IsActiveOrLater(state) || terminal)
                        {
                            startOperation = QuestOperationRef.Absent;
                            recordedStartTime = 0L;
                        }
                        completionOperation = operation;
                    }
                    break;
            }

            record = current.Next(
                next,
                executed,
                startOperation,
                completionOperation,
                pendingOutcome,
                recordedStartTime,
                completes ? current.Completions + 1u : current.Completions,
                current.HasSucceeded || next == QuestLifecycleState.Succeeded,
                current.HasFailed || next == QuestLifecycleState.Failed);
            quests[questId] = record;
            LedgerRevision++;
            return QuestLifecycleResult.Applied;
        }

        private static QuestLifecycleOutcome GetInstanceOutcome(QuestLifecycleRecord record)
        {
            switch (record.State)
            {
                case QuestLifecycleState.Ending:
                    return record.PendingOutcome;
                case QuestLifecycleState.Succeeded:
                    return QuestLifecycleOutcome.Success;
                case QuestLifecycleState.Failed:
                    return QuestLifecycleOutcome.Failure;
                default:
                    return QuestLifecycleOutcome.None;
            }
        }

        public bool TryGetNpc(string npcId, out QuestNpcRecord record)
        {
            record = null;
            NpcEntry entry;
            if (npcId == null || !npcs.TryGetValue(npcId, out entry))
                return false;
            record = entry.Record;
            return true;
        }

        public bool TryGetTask(string npcId, string taskId, out QuestTaskRecord record)
        {
            record = null;
            NpcEntry entry;
            return npcId != null && taskId != null &&
                npcs.TryGetValue(npcId, out entry) && entry.Tasks.TryGetValue(taskId, out record);
        }

        /// <summary>Every NPC row, tombstones included, in ordinal id order.</summary>
        public QuestNpcRecord[] CopyNpcs()
        {
            var result = new QuestNpcRecord[npcs.Count];
            int index = 0;
            foreach (NpcEntry entry in npcs.Values)
                result[index++] = entry.Record;
            Array.Sort(result, (left, right) => string.CompareOrdinal(left.NpcId, right.NpcId));
            return result;
        }

        /// <summary>One NPC's task rows in ordinal id order; empty for an unknown NPC.</summary>
        public QuestTaskRecord[] CopyTasks(string npcId)
        {
            NpcEntry entry;
            if (npcId == null || !npcs.TryGetValue(npcId, out entry))
                return Array.Empty<QuestTaskRecord>();

            var result = new QuestTaskRecord[entry.Tasks.Count];
            entry.Tasks.Values.CopyTo(result, 0);
            Array.Sort(result, (left, right) => string.CompareOrdinal(left.TaskId, right.TaskId));
            return result;
        }

        /// <summary>
        /// Meets or removes an NPC. A first meeting creates the row and must
        /// expect revision zero; every later change must expect the stored
        /// revision. Asking for the membership already held changes nothing and
        /// is answered before the revision is compared, because today's lanes
        /// carry no revision and repeat freely. Removing an NPC returns its
        /// tasks to Unknown, as native RemoveNPC drops them with the NPC, and
        /// raises each task revision so an old task request cannot match after
        /// the NPC is met again.
        /// </summary>
        public QuestTaskResult ApplyMembership(
            string npcId,
            QuestNpcMembership membership,
            ulong expectedNpcRevision,
            QuestOperationRef operation,
            out QuestNpcRecord record)
        {
            record = null;
            if (!QuestLedgerText.IsBoundedId(npcId, MaxIdBytes) ||
                !QuestTaskPolicy.IsDefined(membership) ||
                !operation.IsWellFormed)
                return QuestTaskResult.Invalid;

            NpcEntry entry;
            if (!npcs.TryGetValue(npcId, out entry))
            {
                if (membership == QuestNpcMembership.Removed)
                    return QuestTaskResult.UnknownNpc;
                if (expectedNpcRevision != 0UL)
                    return QuestTaskResult.StaleRevision;
                if (npcs.Count >= MaxNpcs || LedgerRevision == ulong.MaxValue)
                    return QuestTaskResult.CapacityExceeded;

                record = QuestNpcRecord.Create(npcId, QuestNpcMembership.Met, 1UL, operation);
                npcs.Add(npcId, new NpcEntry { Record = record });
                LedgerRevision++;
                return QuestTaskResult.Applied;
            }

            QuestNpcRecord current = entry.Record;
            record = current;
            if (current.Membership == membership)
                return operation.IsPresent && current.LastOperation == operation
                    ? QuestTaskResult.ReplayedSameOperation
                    : QuestTaskResult.Unchanged;
            if (expectedNpcRevision != current.Revision)
                return QuestTaskResult.StaleRevision;
            if (current.Revision == ulong.MaxValue || LedgerRevision == ulong.MaxValue)
                return QuestTaskResult.CapacityExceeded;

            if (membership == QuestNpcMembership.Removed)
            {
                foreach (QuestTaskRecord task in entry.Tasks.Values)
                {
                    if (task.Revision == ulong.MaxValue)
                        return QuestTaskResult.CapacityExceeded;
                }

                var taskIds = new string[entry.Tasks.Count];
                entry.Tasks.Keys.CopyTo(taskIds, 0);
                for (int index = 0; index < taskIds.Length; index++)
                {
                    QuestTaskRecord task = entry.Tasks[taskIds[index]];
                    entry.Tasks[taskIds[index]] = QuestTaskRecord.Create(
                        task.NpcId, task.TaskId, QuestTaskState.Unknown, task.Revision + 1UL, operation);
                }
            }

            record = QuestNpcRecord.Create(npcId, membership, current.Revision + 1UL, operation);
            entry.Record = record;
            LedgerRevision++;
            return QuestTaskResult.Applied;
        }

        /// <summary>
        /// Raises one task's rank. The NPC must already be met: native
        /// SetTaskState meets it implicitly through GetOrCreateNPC, and a
        /// caller mirroring that applies the meeting first, so this method
        /// never changes two rows for one request. A lower rank is ignored and
        /// an equal rank changes nothing, both before the revision is
        /// compared; only a real rise must expect the stored revision (zero
        /// for a task with no row yet).
        /// </summary>
        public QuestTaskResult ApplyTaskState(
            string npcId,
            string taskId,
            QuestTaskState state,
            ulong expectedTaskRevision,
            QuestOperationRef operation,
            out QuestTaskRecord record)
        {
            record = null;
            if (!QuestLedgerText.IsBoundedId(npcId, MaxIdBytes) ||
                !QuestLedgerText.IsBoundedId(taskId, MaxIdBytes) ||
                !QuestTaskPolicy.IsDefined(state) ||
                !operation.IsWellFormed)
                return QuestTaskResult.Invalid;

            NpcEntry entry;
            if (!npcs.TryGetValue(npcId, out entry) || entry.Record.Membership != QuestNpcMembership.Met)
                return QuestTaskResult.UnknownNpc;

            QuestTaskRecord current;
            if (!entry.Tasks.TryGetValue(taskId, out current))
            {
                if (state == QuestTaskState.Unknown)
                    return QuestTaskResult.Unchanged;
                if (expectedTaskRevision != 0UL)
                    return QuestTaskResult.StaleRevision;
                if (entry.Tasks.Count >= MaxTasksPerNpc || LedgerRevision == ulong.MaxValue)
                    return QuestTaskResult.CapacityExceeded;

                record = QuestTaskRecord.Create(npcId, taskId, state, 1UL, operation);
                entry.Tasks.Add(taskId, record);
                LedgerRevision++;
                return QuestTaskResult.Applied;
            }

            record = current;
            int currentRank = QuestTaskPolicy.GetRank(current.State);
            int requestedRank = QuestTaskPolicy.GetRank(state);
            if (requestedRank == currentRank)
                return operation.IsPresent && current.LastOperation == operation
                    ? QuestTaskResult.ReplayedSameOperation
                    : QuestTaskResult.Unchanged;
            if (requestedRank < currentRank)
                return QuestTaskResult.IgnoredRegression;
            if (expectedTaskRevision != current.Revision)
                return QuestTaskResult.StaleRevision;
            if (current.Revision == ulong.MaxValue || LedgerRevision == ulong.MaxValue)
                return QuestTaskResult.CapacityExceeded;

            record = QuestTaskRecord.Create(npcId, taskId, state, current.Revision + 1UL, operation);
            entry.Tasks[taskId] = record;
            LedgerRevision++;
            return QuestTaskResult.Applied;
        }
    }
}
