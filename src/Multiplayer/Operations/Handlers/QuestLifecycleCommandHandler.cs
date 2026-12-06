using System;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The two quest lifecycle routes of the route catalog. Zero is not a
    /// route.
    /// </summary>
    public enum QuestLifecycleCommandRoute : byte
    {
        None = 0,

        /// <summary>
        /// quest.start:v1, the legacy QuestStart message: one start, begun
        /// and committed by one operation.
        /// </summary>
        Start = 1,

        /// <summary>
        /// quest.end:v1, the legacy QuestEnd message: one end, begun and
        /// committed by one operation with the outcome it began with.
        /// </summary>
        End = 2
    }

    /// <summary>
    /// The three expressions of a native quest definition that decide its
    /// life. Zero is not one.
    /// </summary>
    public enum QuestNativeTrigger : byte
    {
        None = 0,

        /// <summary>
        /// start_trigger, which a raised start key rolls for a quest that is
        /// not in use (native IsReadyToStart).
        /// </summary>
        Start = 1,

        /// <summary>
        /// success_trigger, which native IsSucceed rolls for a current quest.
        /// </summary>
        Success = 2,

        /// <summary>
        /// fail_trigger, which native IsFailed rolls for a current quest,
        /// before the success trigger.
        /// </summary>
        Fail = 3
    }

    /// <summary>
    /// The host's own reading of the game's definition of a quest. This is
    /// the only way the handler learns what the game requires, so a request
    /// can never supply it.
    ///
    /// An implementation reads the trigger of the definition it holds for
    /// the id and returns the number native SmartExpression.EvaluateFloat
    /// gives, not the outcome of the dice roll EvaluateChance makes with it.
    /// It must return false, and the handler then refuses the command as
    /// unverifiable, whenever the host cannot name that number from the
    /// campaign's shared state alone: the host holds no definition for the id
    /// (an achievement is not a quest), the expression reads a personal,
    /// session, local or world-object value, the clock or a session timer,
    /// calls a function that changes anything, or cannot be evaluated. It
    /// must not change any state, and it takes nothing from the request but
    /// the quest id.
    /// </summary>
    public interface IQuestNativeConditions
    {
        /// <summary>
        /// The number one trigger of the quest evaluates to in the host's
        /// game, or false when the host cannot name it (value is then
        /// ignored).
        /// </summary>
        bool TryReadTrigger(string questId, QuestNativeTrigger trigger, out float value);
    }

    /// <summary>
    /// Why the host refused a command before the quest ledger was asked. The
    /// values start at 32 so that they never collide with the 1 to 9 of
    /// QuestLifecycleResult, the other set of answers a command's result
    /// can begin with. Zero is not a refusal.
    /// </summary>
    public enum QuestNativeRefusal : byte
    {
        None = 0,

        /// <summary>
        /// A start of a one-time quest that was executed before: native
        /// IsReadyToStart never queues it again.
        /// </summary>
        OneTimeAlreadyExecuted = 32,

        /// <summary>A start whose start trigger certainly does not fire.</summary>
        StartConditionNotMet = 33,

        /// <summary>An end of a quest whose fail and success triggers both certainly do not fire.</summary>
        EndConditionNotMet = 34,

        /// <summary>
        /// An end whose claimed outcome is not the one the triggers give,
        /// failure being tried first as native CheckQuestProgress does.
        /// </summary>
        OutcomeMismatch = 35,

        /// <summary>
        /// A trigger the decision needs that the host cannot name: a dice
        /// roll, a value that is not the campaign's, or no reading at all.
        /// </summary>
        ConditionUnverifiable = 36
    }

    /// <summary>
    /// The host-command handler for quest.start:v1 and quest.end:v1, on top
    /// of the quest lifecycle ledger. One instance serves one route. It holds
    /// no ledger: it reads the campaign's quest ledger, the current epoch's
    /// head ledger and the host's reading of the game's quest conditions
    /// through three accessors, once per command, so a handler, and the
    /// registry that holds it, outlive an epoch change the way the dispatcher
    /// does.
    ///
    /// Registered only by the host composition, which wraps it in
    /// QuestLifecycleHostRoute. The client sender sends its requests in place
    /// of the legacy start and end frames, and the host announces each commit
    /// to the members. The handler itself makes no native call,
    /// runs no script and grants no reward: a commit changes the quest ledger
    /// and the campaign head, and nothing else. The native side of a commit is
    /// the wrapper's effects, called once per commit.
    ///
    /// The host checks the game's own conditions, read from its own game
    /// state, before the quest ledger changes. The sender is trusted for
    /// the request's identity and target only: its quest revision is judged
    /// by the ledger, its outcome is judged here, and nothing else it says
    /// is a reason to start or end a quest. When the first step could be
    /// applied, a start needs the quest not to be a one-time quest that was
    /// executed before and its start trigger to fire; an end needs the fail
    /// trigger, or else the success trigger, to fire, which fixes the
    /// outcome, and the outcome claimed must be that one. A trigger is read
    /// as the number native EvaluateChance rolls against: below 0.01 it never
    /// fires, from 1 on it always does, and between the two it is a dice roll
    /// the host cannot replay. What cannot be checked is refused, and none of
    /// it moves a head: a roll, a trigger that is not the campaign's, a quest
    /// the host holds no reading for, and any start or end that only a script
    /// node (Start Quest, Finish Quest) makes, which no trigger backs and
    /// which is not visible to the host yet. A move the ledger would not
    /// apply is left to its own answer, which changes nothing either.
    ///
    /// The payload is the quest id, the quest revision the sender acted on,
    /// the outcome and the start time. The route fixes the transitions, as
    /// the legacy lane map expands the two messages: a start is BeginStart
    /// then CommitStart, an end is BeginEnd then the commit its outcome
    /// names. Both steps run under the one quest operation reference built
    /// from the authorized context (actor, session epoch, operation ID),
    /// because the ledger lets only the operation that began a start or an
    /// end commit it, and the receipt gate never lets one operation ID carry
    /// a second payload. The actor is never read from the payload. The start
    /// time is still the sender's claim: it is not a condition of the game,
    /// which never sets or reads a quest's start time.
    ///
    /// The result is campaign-only. A commit advances the campaign head
    /// through the head ledger and is recorded with the campaign-only
    /// factory, so the gate proves the acting character's head did not move;
    /// no character's personal state is read or written. Every other answer,
    /// the ledger's or this handler's own refusal, is a deterministic
    /// rejection that names it, with both heads unchanged. Everything a
    /// commit needs is checked before the quest ledger changes, so a command
    /// applies whole or changes nothing.
    ///
    /// Intent policy Required and custody SessionOnly: each press carries one
    /// semantic intent ID, which the dispatcher keeps for this session only. A
    /// retry of the press reuses the intent; a new press mints a new one.
    /// </summary>
    public sealed class QuestLifecycleCommandHandler : IHostCommandHandler
    {
        public const string StartToken = "quest.start:v1";
        public const string EndToken = "quest.end:v1";

        /// <summary>Expected quest revision (u64), outcome (u8) and start time (i64).</summary>
        public const int FixedPayloadBytes = 8 + 1 + 8;

        /// <summary>The longest quest id field: a two-byte length and the longest id.</summary>
        public const int MaximumQuestIdFieldBytes = 2 + QuestLifecycleLedger.MaxIdBytes;

        /// <summary>A one-byte quest id behind its one-byte length.</summary>
        public const int MinimumPayloadBytes = 1 + 1 + FixedPayloadBytes;

        /// <summary>The route's own payload bound, read by the registry.</summary>
        public const int PayloadBound = MaximumQuestIdFieldBytes + FixedPayloadBytes;

        /// <summary>
        /// The answer (u8), the quest state (u8) and the quest revision (u64).
        /// The answer is a QuestLifecycleResult, or a QuestNativeRefusal when
        /// the host refused the command before the ledger was asked.
        /// </summary>
        public const int ResultBytes = 1 + 1 + 8;

        /// <summary>
        /// The least value at which native EvaluateChance can fire: it asks
        /// for 0.01 or more and then rolls a number from 0 to 1 against it.
        /// </summary>
        public const float ChanceFloor = 0.01f;

        /// <summary>
        /// From this value on EvaluateChance always fires, because its roll
        /// is at most 1.
        /// </summary>
        public const float CertainValue = 1f;

        private const string ProducerDomain = "gkcoop.host-command.quest-lifecycle.v1\0";

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        private readonly QuestLifecycleCommandRoute route;
        private readonly Func<QuestLifecycleLedger> currentQuests;
        private readonly Func<ActorOperationHeadLedger> currentHeads;
        private readonly Func<IQuestNativeConditions> currentConditions;

        /// <summary>
        /// The handler for one route. The accessors return the campaign's
        /// quest ledger, the head ledger of the current epoch and the host's
        /// reading of the game's quest conditions; each is called once per
        /// command and its answer is never kept. The head ledger must be the
        /// one behind the dispatcher's authority in that epoch, because the
        /// campaign head it advances is the head the gate reads back before
        /// it records the commit. A missing ledger, a missing reading of the
        /// game's conditions, or a head ledger that does not state the heads
        /// the gate authorized, fails the command before anything changes,
        /// and the dispatcher answers Indeterminate. The quest ledger has no
        /// campaign or epoch identity of its own, so the host may change what
        /// the quest accessor returns only with the campaign, and only
        /// together with a new epoch: inside one epoch the gate's in-memory
        /// receipts could otherwise replay results of the old ledger. A
        /// handler cannot be built without the conditions accessor, so none
        /// can run unchecked.
        /// </summary>
        public QuestLifecycleCommandHandler(
            QuestLifecycleCommandRoute route,
            Func<QuestLifecycleLedger> currentQuests,
            Func<ActorOperationHeadLedger> currentHeads,
            Func<IQuestNativeConditions> currentConditions)
        {
            if (!IsDefined(route))
                throw new ArgumentOutOfRangeException(nameof(route));
            if (currentQuests == null)
                throw new ArgumentNullException(nameof(currentQuests));
            if (currentHeads == null)
                throw new ArgumentNullException(nameof(currentHeads));
            if (currentConditions == null)
                throw new ArgumentNullException(nameof(currentConditions));

            this.route = route;
            this.currentQuests = currentQuests;
            this.currentHeads = currentHeads;
            this.currentConditions = currentConditions;
        }

        public QuestLifecycleCommandRoute Route => route;

        public string HandlerToken => GetHandlerToken(route);

        public int MaximumPayloadBytes => PayloadBound;

        public HostCommandIntentPolicy IntentPolicy => HostCommandIntentPolicy.Required;

        public HostCommandCustodyClass CustodyClass => HostCommandCustodyClass.SessionOnly;

        public static bool IsDefined(QuestLifecycleCommandRoute route)
        {
            return route == QuestLifecycleCommandRoute.Start || route == QuestLifecycleCommandRoute.End;
        }

        /// <summary>The route's token, or null for an undefined route.</summary>
        public static string GetHandlerToken(QuestLifecycleCommandRoute route)
        {
            switch (route)
            {
                case QuestLifecycleCommandRoute.Start:
                    return StartToken;
                case QuestLifecycleCommandRoute.End:
                    return EndToken;
                default:
                    return null;
            }
        }

        /// <summary>
        /// The canonical payload: the quest id as the ledger's byte form
        /// writes one (a length of one byte below 128, otherwise two, then 1
        /// to 1,024 bytes of strict UTF-8), the expected quest revision, the
        /// outcome and the start time, integers little-endian. A start names
        /// no outcome and may carry a start time; an end names Success or
        /// Failure and carries no start time. The expected revision is never
        /// zero. Anything else is refused, so a value has one encoding.
        /// </summary>
        public static bool TryEncodePayload(
            QuestLifecycleCommandRoute route,
            string questId,
            ulong expectedQuestRevision,
            QuestLifecycleOutcome outcome,
            long startTime,
            out byte[] payload)
        {
            payload = null;
            if (!IsDefined(route) ||
                !QuestLedgerText.IsBoundedId(questId, QuestLifecycleLedger.MaxIdBytes) ||
                !IsWellFormed(route, expectedQuestRevision, outcome, startTime))
                return false;

            int idBytes = StrictUtf8.GetByteCount(questId);
            int prefix = idBytes >= 128 ? 2 : 1;
            var bytes = new byte[prefix + idBytes + FixedPayloadBytes];
            int position = 0;
            if (prefix == 2)
            {
                bytes[position++] = (byte)((idBytes & 0x7f) | 0x80);
                bytes[position++] = (byte)(idBytes >> 7);
            }
            else
            {
                bytes[position++] = (byte)idBytes;
            }

            position += StrictUtf8.GetBytes(questId, 0, questId.Length, bytes, position);
            WriteUInt64(bytes, ref position, expectedQuestRevision);
            bytes[position++] = (byte)outcome;
            WriteUInt64(bytes, ref position, unchecked((ulong)startTime));
            payload = bytes;
            return true;
        }

        /// <summary>
        /// Reads a payload of the route, or refuses it whole: a length, an id
        /// or a field the route does not allow, a short input and a trailing
        /// byte are each a refusal. Whatever this accepts encodes back to
        /// the same bytes.
        /// </summary>
        public static bool TryDecodePayload(
            QuestLifecycleCommandRoute route,
            byte[] payload,
            out string questId,
            out ulong expectedQuestRevision,
            out QuestLifecycleOutcome outcome,
            out long startTime)
        {
            return TryDecode(
                route,
                payload,
                out questId,
                out expectedQuestRevision,
                out outcome,
                out startTime,
                out int _);
        }

        /// <summary>
        /// The trigger identity the host expects for a payload of the route:
        /// the route's token and the SHA-256 digest of the producer tuple,
        /// which is the domain "gkcoop.host-command.quest-lifecycle.v1" and a
        /// zero byte, the token, a zero byte, the quest id field exactly as
        /// the payload carries it, and the outcome byte. The expected revision
        /// and the start time are parameters of the command, not part of its
        /// producer. False for a payload the route refuses.
        /// </summary>
        public static bool TryDeriveTriggerIdentity(
            QuestLifecycleCommandRoute route,
            byte[] canonicalPayload,
            out ActorOperationTriggerIdentity expected)
        {
            expected = null;
            if (!TryDecode(
                    route,
                    canonicalPayload,
                    out string _,
                    out ulong _,
                    out QuestLifecycleOutcome outcome,
                    out long _,
                    out int idFieldBytes))
                return false;

            string token = GetHandlerToken(route);
            int domainBytes = ProducerDomain.Length;
            var tuple = new byte[domainBytes + token.Length + 1 + idFieldBytes + 1];
            int position = 0;
            for (int index = 0; index < domainBytes; index++)
                tuple[position++] = (byte)ProducerDomain[index];
            for (int index = 0; index < token.Length; index++)
                tuple[position++] = (byte)token[index];
            tuple[position++] = 0;
            Buffer.BlockCopy(canonicalPayload, 0, tuple, position, idFieldBytes);
            position += idFieldBytes;
            tuple[position] = (byte)outcome;

            byte[] digest;
            using (SHA256 sha = SHA256.Create())
                digest = sha.ComputeHash(tuple);

            return ActorOperationTriggerIdentity.TryCreate(
                token,
                digest,
                out expected,
                out ActorOperationFailure _);
        }

        public bool TryDeriveTriggerIdentity(
            byte[] canonicalPayload,
            out ActorOperationTriggerIdentity expected)
        {
            return TryDeriveTriggerIdentity(route, canonicalPayload, out expected);
        }

        /// <summary>
        /// Applies the route's two transitions for the authorized actor and
        /// reports the result. The result bytes are the answer (the ledger's,
        /// or this handler's refusal of a command the game's conditions do not
        /// allow), the quest's state and its revision after the command (zero
        /// state and revision for a quest the ledger does not hold).
        /// </summary>
        public ActorOperationTerminalResult Execute(
            ActorOperationContext context,
            byte[] canonicalPayload)
        {
            // The dispatcher passes the context the gate authorized and the
            // bytes the trigger was derived from; anything else changes
            // nothing and reports no outcome.
            if (context == null ||
                !TryDecode(
                    route,
                    canonicalPayload,
                    out string questId,
                    out ulong expectedQuestRevision,
                    out QuestLifecycleOutcome outcome,
                    out long startTime,
                    out int _))
                return null;

            // The two ledgers and the host's reading of the game's conditions
            // are read once, here. The head ledger must state exactly the
            // heads the gate has just authorized, or the campaign head could
            // not be advanced after the quest changed.
            QuestLifecycleLedger quests = currentQuests();
            if (quests == null)
            {
                throw new InvalidOperationException(
                    "The quest handler has no quest ledger to apply the command to.");
            }

            ActorOperationHeadLedger heads = currentHeads();
            if (heads == null ||
                heads.CurrentSessionEpoch != context.SessionEpoch ||
                !heads.TryGetHeads(
                    context.AuthenticatedActorSteamId,
                    out ulong campaignRevision,
                    out ulong characterRevision) ||
                campaignRevision != context.ExpectedCampaignRevision ||
                characterRevision != context.ExpectedCharacterRevision)
            {
                throw new InvalidOperationException(
                    "The quest handler has no head ledger, or it does not state the heads the gate authorized.");
            }

            IQuestNativeConditions conditions = currentConditions();
            if (conditions == null)
            {
                throw new InvalidOperationException(
                    "The quest handler has no reading of the game's quest conditions to check the command against.");
            }

            // A start or an end is two transitions. The counters both would
            // raise, and the campaign head, must have room for the whole
            // command before the first transition is applied; otherwise the
            // first could apply alone.
            quests.TryGet(questId, out QuestLifecycleRecord current);
            if (campaignRevision == ulong.MaxValue ||
                (current != null && !HasRoomForTwoSteps(quests, current)))
            {
                return Reject(context, QuestLifecycleResult.CapacityExceeded, current);
            }

            QuestLifecycleTransition first;
            QuestLifecycleTransition second;
            if (route == QuestLifecycleCommandRoute.Start)
            {
                first = QuestLifecycleTransition.BeginStart;
                second = QuestLifecycleTransition.CommitStart;
            }
            else
            {
                first = QuestLifecycleTransition.BeginEnd;
                second = outcome == QuestLifecycleOutcome.Success
                    ? QuestLifecycleTransition.CommitSuccess
                    : QuestLifecycleTransition.CommitFailure;
            }

            // The game's own conditions, read from the host's game state and
            // judged before the quest ledger changes: a refusal here leaves
            // the quest, the ledger and both heads exactly as they were. A
            // quest the ledger does not hold has nothing to judge, and the
            // ledger answers it.
            if (current != null)
            {
                QuestNativeRefusal refusal = CheckNativeConditions(first, current, outcome, conditions);
                if (refusal != QuestNativeRefusal.None)
                    return Reject(context, refusal, current);
            }

            // One operation owns both steps. The begin records no start
            // time; the commit of a start records the payload's, and an end
            // carries none.
            var operation = new QuestOperationRef(
                context.AuthenticatedActorSteamId,
                context.SessionEpoch,
                context.OperationId);
            QuestLifecycleResult answer = quests.Apply(
                questId,
                first,
                expectedQuestRevision,
                operation,
                outcome,
                0L,
                out QuestLifecycleRecord record);
            if (answer != QuestLifecycleResult.Applied)
                return Reject(context, answer, record);

            // The first step left exactly the state the second needs, owned
            // by this operation, at a revision the host read itself.
            answer = quests.Apply(
                questId,
                second,
                record.Revision,
                operation,
                outcome,
                startTime,
                out record);
            if (answer != QuestLifecycleResult.Applied)
            {
                throw new InvalidOperationException(
                    "The quest ledger refused the second step of a command whose first step it applied.");
            }

            if (!heads.TryAdvance(
                    context,
                    ActorOperationMutationScope.Campaign,
                    out ulong advancedCampaignRevision,
                    out ulong unchangedCharacterRevision,
                    out ActorOperationHeadLedgerFailure _))
            {
                throw new InvalidOperationException(
                    "The head ledger refused to advance the campaign head of an applied quest command.");
            }

            if (!ActorOperationTerminalResult.TryCreateCommittedCampaignOnly(
                    advancedCampaignRevision,
                    unchangedCharacterRevision,
                    Describe((byte)QuestLifecycleResult.Applied, record),
                    out ActorOperationTerminalResult committed))
            {
                throw new InvalidOperationException(
                    "A campaign-only commit could not be built from the advanced heads.");
            }

            return committed;
        }

        /// <summary>
        /// Whether the ledger would let both transitions of this route raise
        /// the quest's revision, the ledger revision and, for an end, the
        /// completion count. The ledger refuses a transition that would wrap
        /// any of them.
        /// </summary>
        private bool HasRoomForTwoSteps(QuestLifecycleLedger quests, QuestLifecycleRecord current)
        {
            return current.Revision < ulong.MaxValue - 1UL &&
                quests.LedgerRevision < ulong.MaxValue - 1UL &&
                (route == QuestLifecycleCommandRoute.Start || current.Completions != uint.MaxValue);
        }

        /// <summary>
        /// Judges a command against the game's own conditions for the first
        /// transition of its route (BeginStart or BeginEnd). The quest is the
        /// record the host's ledger holds, the conditions are the host's
        /// reading of the definition, and the only thing taken from the
        /// request is the outcome the sender claims, which is judged, never
        /// believed. It changes nothing.
        ///
        /// The conditions guard a move that could happen. When the ledger
        /// would not apply the transition from the stored state, the ledger's
        /// own answer (attached to the instance that exists, illegal,
        /// terminal) stands and no trigger is read, so a late duplicate still
        /// learns what exists.
        ///
        /// A start needs, as native IsReadyToStart does, a quest that is not
        /// one-time and executed, and a start trigger that always fires. An
        /// end needs the outcome native CheckQuestProgress would reach: the
        /// fail trigger tried first, then the success trigger. A trigger is
        /// classified by the rule of EvaluateChance: below ChanceFloor it
        /// never fires, from CertainValue on it always does, between the two
        /// it is a dice roll, and a value the host cannot name (or that is not
        /// a finite number) is unreadable. A roll or an unreadable trigger the
        /// decision depends on is ConditionUnverifiable, even when the claim
        /// would match one outcome of the roll. Any other transition is
        /// ConditionUnverifiable too, so an unforeseen call fails closed.
        /// </summary>
        public static QuestNativeRefusal CheckNativeConditions(
            QuestLifecycleTransition first,
            QuestLifecycleRecord current,
            QuestLifecycleOutcome claimedOutcome,
            IQuestNativeConditions conditions)
        {
            if (current == null)
                throw new ArgumentNullException(nameof(current));
            if (conditions == null)
                throw new ArgumentNullException(nameof(conditions));

            if (first != QuestLifecycleTransition.BeginStart && first != QuestLifecycleTransition.BeginEnd)
                return QuestNativeRefusal.ConditionUnverifiable;

            if (!QuestLifecyclePolicy.IsLegal(current.State, first, current.OneTime))
                return QuestNativeRefusal.None;

            return first == QuestLifecycleTransition.BeginStart
                ? CheckStart(current, conditions)
                : CheckEnd(current, claimedOutcome, conditions);
        }

        private static QuestNativeRefusal CheckStart(QuestLifecycleRecord current, IQuestNativeConditions conditions)
        {
            // IsReadyToStart, first clause: a one-time quest that was
            // executed once is never ready again. The ledger lets a start
            // begin from a quest that was only ever executed, so this is the
            // host's check.
            if (current.OneTime && current.Executed)
                return QuestNativeRefusal.OneTimeAlreadyExecuted;

            // IsReadyToStart, second clause: the start trigger fires.
            switch (Read(conditions, current.QuestId, QuestNativeTrigger.Start))
            {
                case TriggerReading.Certain:
                    return QuestNativeRefusal.None;
                case TriggerReading.Never:
                    return QuestNativeRefusal.StartConditionNotMet;
                default:
                    return QuestNativeRefusal.ConditionUnverifiable;
            }
        }

        private static QuestNativeRefusal CheckEnd(
            QuestLifecycleRecord current,
            QuestLifecycleOutcome claimedOutcome,
            IQuestNativeConditions conditions)
        {
            // CheckQuestProgress tries the fail trigger first, so a quest
            // whose triggers both fire fails, and the success trigger is not
            // consulted once the fail trigger fires.
            QuestLifecycleOutcome derived;
            switch (Read(conditions, current.QuestId, QuestNativeTrigger.Fail))
            {
                case TriggerReading.Certain:
                    derived = QuestLifecycleOutcome.Failure;
                    break;
                case TriggerReading.Never:
                    switch (Read(conditions, current.QuestId, QuestNativeTrigger.Success))
                    {
                        case TriggerReading.Certain:
                            derived = QuestLifecycleOutcome.Success;
                            break;
                        case TriggerReading.Never:
                            return QuestNativeRefusal.EndConditionNotMet;
                        default:
                            return QuestNativeRefusal.ConditionUnverifiable;
                    }

                    break;
                default:
                    return QuestNativeRefusal.ConditionUnverifiable;
            }

            return derived == claimedOutcome
                ? QuestNativeRefusal.None
                : QuestNativeRefusal.OutcomeMismatch;
        }

        /// <summary>
        /// What one trigger came to when the host read it, by the rule of
        /// native EvaluateChance.
        /// </summary>
        private enum TriggerReading
        {
            /// <summary>The host cannot name the number.</summary>
            Unreadable = 0,

            /// <summary>Below the chance floor: it never fires.</summary>
            Never = 1,

            /// <summary>From the floor to below 1: a dice roll.</summary>
            Chance = 2,

            /// <summary>From 1 on: it always fires.</summary>
            Certain = 3
        }

        private static TriggerReading Read(
            IQuestNativeConditions conditions,
            string questId,
            QuestNativeTrigger trigger)
        {
            if (!conditions.TryReadTrigger(questId, trigger, out float value) ||
                float.IsNaN(value) ||
                float.IsInfinity(value))
                return TriggerReading.Unreadable;
            if (value < ChanceFloor)
                return TriggerReading.Never;
            return value >= CertainValue ? TriggerReading.Certain : TriggerReading.Chance;
        }

        private static ActorOperationTerminalResult Reject(
            ActorOperationContext context,
            QuestLifecycleResult answer,
            QuestLifecycleRecord record)
        {
            return Reject(context, (byte)answer, record);
        }

        private static ActorOperationTerminalResult Reject(
            ActorOperationContext context,
            QuestNativeRefusal refusal,
            QuestLifecycleRecord record)
        {
            return Reject(context, (byte)refusal, record);
        }

        /// <summary>
        /// A deterministic rejection built from the heads the gate
        /// authorized, so no head moves, whatever the reason.
        /// </summary>
        private static ActorOperationTerminalResult Reject(
            ActorOperationContext context,
            byte answer,
            QuestLifecycleRecord record)
        {
            if (!ActorOperationTerminalResult.TryCreateDeterministicRejection(
                    context.ExpectedCampaignRevision,
                    context.ExpectedCharacterRevision,
                    Describe(answer, record),
                    out ActorOperationTerminalResult rejected))
            {
                throw new InvalidOperationException(
                    "A rejection could not be built from the authorized heads.");
            }

            return rejected;
        }

        private static byte[] Describe(byte answer, QuestLifecycleRecord record)
        {
            var bytes = new byte[ResultBytes];
            int position = 0;
            bytes[position++] = answer;
            bytes[position++] = record == null ? (byte)0 : (byte)record.State;
            WriteUInt64(bytes, ref position, record == null ? 0UL : record.Revision);
            return bytes;
        }

        /// <summary>
        /// The field rules of a route, which are the ledger's request shapes
        /// for the route's two transitions: a start carries no outcome, an
        /// end carries Success or Failure and no start time, and no request
        /// expects revision zero.
        /// </summary>
        private static bool IsWellFormed(
            QuestLifecycleCommandRoute route,
            ulong expectedQuestRevision,
            QuestLifecycleOutcome outcome,
            long startTime)
        {
            if (expectedQuestRevision == 0UL)
                return false;
            if (route == QuestLifecycleCommandRoute.Start)
                return outcome == QuestLifecycleOutcome.None;
            return route == QuestLifecycleCommandRoute.End && startTime == 0L &&
                (outcome == QuestLifecycleOutcome.Success || outcome == QuestLifecycleOutcome.Failure);
        }

        private static bool TryDecode(
            QuestLifecycleCommandRoute route,
            byte[] payload,
            out string questId,
            out ulong expectedQuestRevision,
            out QuestLifecycleOutcome outcome,
            out long startTime,
            out int idFieldBytes)
        {
            questId = null;
            expectedQuestRevision = 0UL;
            outcome = QuestLifecycleOutcome.None;
            startTime = 0L;
            idFieldBytes = 0;
            if (!IsDefined(route) || payload == null ||
                payload.Length < MinimumPayloadBytes || payload.Length > PayloadBound)
                return false;

            // A length below 128 takes one byte and any other takes two, so a
            // two-byte prefix whose high part is zero is a second spelling of
            // a short length and is refused.
            int length = payload[0] & 0x7f;
            int prefix = 1;
            if ((payload[0] & 0x80) != 0)
            {
                if ((payload[1] & 0x80) != 0 || payload[1] == 0)
                    return false;
                length |= payload[1] << 7;
                prefix = 2;
            }

            if (length == 0 || length > QuestLifecycleLedger.MaxIdBytes ||
                payload.Length != prefix + length + FixedPayloadBytes)
                return false;

            string id;
            try
            {
                id = StrictUtf8.GetString(payload, prefix, length);
            }
            catch (DecoderFallbackException)
            {
                return false;
            }

            int position = prefix + length;
            ulong revision = ReadUInt64(payload, ref position);
            var named = (QuestLifecycleOutcome)payload[position++];
            long time = unchecked((long)ReadUInt64(payload, ref position));
            if (!QuestLedgerText.IsBoundedId(id, QuestLifecycleLedger.MaxIdBytes) ||
                !IsWellFormed(route, revision, named, time))
                return false;

            questId = id;
            expectedQuestRevision = revision;
            outcome = named;
            startTime = time;
            idFieldBytes = prefix + length;
            return true;
        }

        /// <summary>
        /// Reads the result of a route answer: the answer, the quest state
        /// after the command and the quest revision after it. False for any
        /// other length, so the client never learns from a malformed result.
        /// </summary>
        public static bool TryDecodeResult(
            byte[] result,
            out byte answer,
            out byte state,
            out ulong revision)
        {
            answer = 0;
            state = 0;
            revision = 0UL;
            if (result == null || result.Length != ResultBytes)
                return false;

            int position = 0;
            answer = result[position++];
            state = result[position++];
            revision = ReadUInt64(result, ref position);
            return true;
        }

        private static void WriteUInt64(byte[] buffer, ref int position, ulong value)
        {
            for (int shift = 0; shift < 64; shift += 8)
                buffer[position++] = (byte)(value >> shift);
        }

        private static ulong ReadUInt64(byte[] buffer, ref int position)
        {
            ulong value = 0UL;
            for (int shift = 0; shift < 64; shift += 8)
                value |= (ulong)buffer[position++] << shift;
            return value;
        }
    }
}
