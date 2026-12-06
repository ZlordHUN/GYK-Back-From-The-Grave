using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// What a member's request learned from one answer of the host. Answered is false when the answer could not be
    /// read at all. Retrying means the answer was a stale revision and the request is resent once on the revision it
    /// names. Committed means the host committed it; the host's announcement applies it here. Dropped means a stale
    /// answer that was not resent.
    /// </summary>
    public struct QuestLifecycleMemberReport
    {
        public bool Answered;
        public byte Answer;

        /// <summary>The quest state the host left after the command (the ledger's state byte). Zero when unread.</summary>
        public byte State;
        public ulong Revision;
        public bool Retrying;
        public bool Committed;
        public bool Dropped;
        public int RetriesMade;
    }

    /// <summary>
    /// The member side of quest.start:v1 and quest.end:v1: encodes a request with its own intent, sends it, and resends
    /// it once, automatically, when the host refuses it only because its expected revision is stale. The resend uses the
    /// revision the refusal names and a fresh intent, so it goes through every host check again: the trigger, the legal
    /// transition and the ledger. A second stale refusal is reported and dropped. No native call is made here.
    /// </summary>
    public static class QuestLifecycleMemberRequests
    {
        /// <summary>The automatic resends one original request may make.</summary>
        public const int MaximumAutomaticRetries = 1;

        public static readonly byte StaleAnswer = (byte)QuestLifecycleResult.StaleRevision;
        public static readonly byte AppliedAnswer = (byte)QuestLifecycleResult.Applied;

        /// <summary>True for a stale refusal that names a revision, while the request has resends left.</summary>
        public static bool ShouldRetry(byte answer, ulong answeredRevision, int retriesMade)
        {
            return answer == StaleAnswer && answeredRevision != 0UL &&
                retriesMade >= 0 && retriesMade < MaximumAutomaticRetries;
        }

        /// <summary>
        /// Sends one request through the client sender. transmit carries the encoded frame to the host. The answer is
        /// read in the sender's completion callback, which reports it, and resends once when ShouldRetry holds. False
        /// when the request could not be built or tracked; nothing was sent then.
        /// </summary>
        public static bool TrySend(
            HostCommandClientSender sender,
            Action<byte[]> transmit,
            Func<long> nowTicks,
            QuestLifecycleCommandRoute route,
            string questId,
            ulong revision,
            QuestLifecycleOutcome outcome,
            int retriesMade,
            Action<QuestLifecycleMemberReport> report,
            out HostCommandClientFailure failure,
            Func<bool> stillCurrent = null)
        {
            failure = HostCommandClientFailure.RequestRejected;
            if (sender == null || transmit == null || nowTicks == null || report == null ||
                string.IsNullOrEmpty(questId) || revision == 0UL || !IsCurrent(stillCurrent))
                return false;
            if (!QuestLifecycleCommandHandler.TryEncodePayload(route, questId, revision, outcome, 0L, out byte[] payload) ||
                !QuestLifecycleCommandHandler.TryDeriveTriggerIdentity(route, payload, out ActorOperationTriggerIdentity trigger))
                return false;

            // One intent for each send. A resend is a new send, so it carries a new intent.
            byte[] intentId = Guid.NewGuid().ToByteArray();
            if (!sender.TrySend(trigger, payload, intentId, nowTicks(),
                    answer => OnAnswer(sender, transmit, nowTicks, route, questId, outcome, retriesMade, report, answer,
                        stillCurrent),
                    out byte[] message, out failure))
                return false;

            if (!IsCurrent(stillCurrent)) return false;
            transmit(message);
            return true;
        }

        /// <summary>Reads one answer: a committed or rejected result carrying the answer code and the quest revision.</summary>
        public static bool TryReadAnswer(HostCommandOutcome outcome, out byte code, out ulong revision)
        {
            return TryReadAnswerState(outcome, out code, out _, out revision);
        }

        /// <summary>
        /// Reads one answer with the quest state the host left after the command. For a committed end that state names
        /// the outcome the host committed; the member's native end follows it, not the outcome the member asked for.
        /// </summary>
        public static bool TryReadAnswerState(HostCommandOutcome outcome, out byte code, out byte state, out ulong revision)
        {
            code = 0;
            state = 0;
            revision = 0UL;
            return outcome != null && outcome.Kind == HostCommandOutcomeKind.Completed && outcome.Result != null &&
                (outcome.Result.Disposition == HostCommandDisposition.Committed ||
                 outcome.Result.Disposition == HostCommandDisposition.Rejected) &&
                QuestLifecycleCommandHandler.TryDecodeResult(outcome.Result.GetCanonicalResult(), out code, out state, out revision);
        }

        private static void OnAnswer(
            HostCommandClientSender sender,
            Action<byte[]> transmit,
            Func<long> nowTicks,
            QuestLifecycleCommandRoute route,
            string questId,
            QuestLifecycleOutcome outcome,
            int retriesMade,
            Action<QuestLifecycleMemberReport> report,
            HostCommandOutcome answer,
            Func<bool> stillCurrent)
        {
            if (!IsCurrent(stillCurrent)) return;
            var result = new QuestLifecycleMemberReport { RetriesMade = retriesMade };
            if (!TryReadAnswerState(answer, out byte code, out byte state, out ulong revision))
            {
                report(result);
                return;
            }

            result.Answered = true;
            result.Answer = code;
            result.State = state;
            result.Revision = revision;
            if (ShouldRetry(code, revision, retriesMade))
            {
                result.Retrying = true;
                report(result);
                if (TrySend(sender, transmit, nowTicks, route, questId, revision, outcome, retriesMade + 1, report,
                        out HostCommandClientFailure _, stillCurrent))
                    return;

                result.Retrying = false;
                result.Dropped = true;
                report(result);
                return;
            }

            result.Committed = code == AppliedAnswer;
            result.Dropped = code == StaleAnswer;
            report(result);
        }

        private static bool IsCurrent(Func<bool> stillCurrent)
        {
            if (stillCurrent == null) return true;
            try { return stillCurrent(); }
            catch (Exception) { return false; }
        }
    }

    /// <summary>
    /// The acting member's side of its own quest start or end. The host decides the request. When the host commits it,
    /// this member's own game runs the native start or end once, and the host's announcement of that commit is absorbed
    /// here, so the observer path never runs on top of the native call. A refusal applies nothing from the request. The
    /// game-facing side supplies the save token and makes the native call; this class holds no game object.
    /// Order of events for one quest, both ways round:
    /// - answer first: the committed answer settles the request and runs the native call; the announcement then matches
    ///   the settled request and is absorbed, and any repeat of it is absorbed too;
    /// - announcement first: the announcement is held while the request waits; the committed answer runs the native call
    ///   and drops the held announcement; a refused or unanswered request applies the held announcement on the observer
    ///   path, since the host committed it for someone else.
    /// A waiting request, a settled request and the one native call are bound to the session (generation) and the save
    /// token they were made under, so a late answer after a session or save change finds nothing to do.
    /// A stopped native call leaves the quest system as it found it (the route puts the quest back on its list and clears the
    /// in-progress flags), so the same trigger reaches the prefix again at the next quest check. The gate keeps that
    /// from becoming a request loop: a request for a quest and direction that waits is not sent again, and after a
    /// refusal or no answer the next request for that quest and direction waits a growing time (5 seconds, doubling to
    /// 60 seconds; the caller passes the clock in, in the host command clock's 100-nanosecond ticks). A commit, or a
    /// session reset, clears the wait. A quest and direction that the host never commits is asked for at most
    /// MaximumRequestsPerQuestDirection times in a session; the wait and that count are kept across a request that
    /// could not be sent, so a failed send never restarts them.
    /// An end request is bound to its quest by identity: the QuestSystem, the quest's catalog definition and the native
    /// state that was stopped. A host snapshot publishes a new QuestState object for every quest that stays active, so
    /// the route may move the binding to the quest's current object (RebindNativeEnd) once it has proved that the new
    /// object is the same quest; the gate itself still lets only the exact bound object through.
    /// </summary>
    public sealed class QuestMemberNativeGate
    {
        /// <summary>What the game does after one answer to a waiting request.</summary>
        public enum AnswerStep
        {
            /// <summary>Nothing runs: a refusal, a duplicate, a replayed or late answer, or an unanswered request.</summary>
            Nothing = 0,

            /// <summary>The host committed the request: the native call runs once, for this request.</summary>
            RunNative = 1,

            /// <summary>The request was not committed, and the host's announcement of the quest arrived first and was held.</summary>
            ApplyHeldAnnouncement = 2,
        }

        /// <summary>One request this member sent, from its send to the native call it may make.</summary>
        public sealed class Ticket
        {
            internal Ticket(string questId, bool start, bool succeeded, int generation, object saveToken)
            {
                QuestId = questId;
                Start = start;
                Succeeded = succeeded;
                Generation = generation;
                SaveToken = saveToken;
            }

            public string QuestId { get; }

            /// <summary>True for a start, false for an end.</summary>
            public bool Start { get; }

            /// <summary>For an end, the outcome the member asked for. The host may commit the other one.</summary>
            public bool Succeeded { get; }

            /// <summary>
            /// For an end, the outcome the host committed, read from the answer's state. The native end runs with this
            /// one, never with the requested one. Set when the request is settled.
            /// </summary>
            public bool CommittedSucceeded { get; internal set; }

            internal int Generation { get; }

            internal object SaveToken { get; }

            /// <summary>True when the host's announcement of this quest arrived while the request waited.</summary>
            public bool HasHeldAnnouncement { get; internal set; }

            /// <summary>The outcome of the held announcement, for an end.</summary>
            public bool HeldSucceeded { get; internal set; }

            internal bool NativeUsed { get; set; }

            internal object NativeQuestSystem { get; set; }

            internal object NativeQuestState { get; set; }

            internal bool NativeEndQueued { get; set; }

            internal object NativeQuestDefinition { get; set; }

            internal bool NativeStartQueued { get; set; }

            // Route-owned identity for a dequeued native start. The request
            // sender carries this lifetime across every automatic stale retry.
            internal object NativeStartLifetime { get; set; }
        }

        /// <summary>The most quests this gate tracks at once. The quest ledger bounds the quests a session can hold.</summary>
        public const int MaximumTrackedQuests = QuestLifecycleLedger.MaxQuests;

        /// <summary>The wait before the next request for a quest and direction after the first refusal or silence: 5 seconds.</summary>
        public const long FirstResendWaitTicks = 5L * TimeSpan.TicksPerSecond;

        /// <summary>The longest wait between two requests for one quest and direction: 60 seconds.</summary>
        public const long MaximumResendWaitTicks = 60L * TimeSpan.TicksPerSecond;

        /// <summary>The most resend waits the gate keeps: one for each direction of each tracked quest.</summary>
        public const int MaximumResendWaits = 2 * MaximumTrackedQuests;

        /// <summary>
        /// The most requests a member sends for one quest and direction in a session while the host never commits one.
        /// Each request takes one of the member's host command receipts, which a session never gives back. A commit, a
        /// held announcement of the host's own move, or a session reset clears the count.
        /// </summary>
        public const int MaximumRequestsPerQuestDirection = 10;

        /// <summary>One quest direction's resend wait: when it ends, and the wait the next refusal will double.</summary>
        private sealed class ResendWait
        {
            internal long EndsAt;
            internal long Length;
            internal object OwnerToken;
        }

        private readonly Dictionary<string, Ticket> waiting = new Dictionary<string, Ticket>(StringComparer.Ordinal);
        private readonly Dictionary<string, Ticket> settled = new Dictionary<string, Ticket>(StringComparer.Ordinal);
        private readonly Dictionary<string, ResendWait> resendWaits = new Dictionary<string, ResendWait>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> requestsSent = new Dictionary<string, int>(StringComparer.Ordinal);
        private Ticket scope;
        private int generation;
        private object currentSaveToken;

        private bool EnsureSave(object saveToken)
        {
            if (saveToken == null) return false;
            if (ReferenceEquals(currentSaveToken, saveToken)) return true;
            currentSaveToken = saveToken;
            waiting.Clear();
            settled.Clear();
            resendWaits.Clear();
            requestsSent.Clear();
            scope = null;
            generation++;
            return true;
        }

        private static string ResendKey(string questId, bool start)
        {
            return (start ? "S" : "E") + questId;
        }

        /// <summary>True while a request of this direction for the quest waits for its answer, in this session and save.</summary>
        public bool IsWaitingFor(string questId, bool start, object saveToken)
        {
            return EnsureSave(saveToken) && !string.IsNullOrEmpty(questId) && waiting.TryGetValue(questId, out Ticket current) &&
                current.Start == start && ReferenceEquals(current.SaveToken, saveToken);
        }

        /// <summary>True only for the still-pending ticket bound to this exact native state and save.</summary>
        public bool IsWaitingForNativeEnd(string questId, object questSystem, object questState, object saveToken)
        {
            return TryGetWaitingNativeEnd(questId, questSystem, questState, saveToken, out _);
        }

        public bool TryGetWaitingNativeEnd(string questId, object questSystem, object questState,
            object saveToken, out Ticket ticket)
        {
            ticket = null;
            return EnsureSave(saveToken) && !string.IsNullOrEmpty(questId) && questSystem != null && questState != null &&
                waiting.TryGetValue(questId, out Ticket current) && !current.Start &&
                ReferenceEquals(current.SaveToken, saveToken) && ReferenceEquals(current.NativeQuestSystem, questSystem) &&
                ReferenceEquals(current.NativeQuestState, questState) && (ticket = current) != null;
        }

        /// <summary>
        /// The waiting end request of the quest in this save, when it is bound to this QuestSystem. The route uses it to
        /// find the request a stopped end may belong to when the state native stopped is a newer object of the same
        /// quest; it decides nothing by itself.
        /// </summary>
        public bool TryGetWaitingEndOfQuest(string questId, object questSystem, object saveToken, out Ticket ticket)
        {
            ticket = null;
            return EnsureSave(saveToken) && !string.IsNullOrEmpty(questId) && questSystem != null &&
                waiting.TryGetValue(questId, out Ticket current) && !current.Start && current.Generation == generation &&
                ReferenceEquals(current.SaveToken, saveToken) && ReferenceEquals(current.NativeQuestSystem, questSystem) &&
                current.NativeQuestState != null && (ticket = current) != null;
        }

        /// <summary>
        /// Moves a waiting or settled end request from the native state it was bound to onto another object of the same
        /// quest. The route calls it only after it proved that the new object is that quest: the same QuestSystem, the
        /// quest's own catalog definition, the only row of the quest, and the bound object gone from the native lists.
        /// The request must still be live, unused, of this session and save, and bound to exactly
        /// <paramref name="boundState"/>, so a request is never moved twice from a foreign object, and a spent request
        /// is never revived.
        /// </summary>
        public bool RebindNativeEnd(Ticket ticket, object questSystem, object boundState, object currentState,
            object saveToken)
        {
            if (!EnsureSave(saveToken) || ticket == null || ticket.Start || ticket.NativeUsed || questSystem == null ||
                boundState == null || currentState == null || ReferenceEquals(boundState, currentState) ||
                ticket.Generation != generation || !ReferenceEquals(ticket.SaveToken, saveToken) ||
                !ReferenceEquals(ticket.NativeQuestSystem, questSystem) ||
                !ReferenceEquals(ticket.NativeQuestState, boundState))
                return false;
            bool live = (waiting.TryGetValue(ticket.QuestId, out Ticket pending) && ReferenceEquals(pending, ticket)) ||
                (settled.TryGetValue(ticket.QuestId, out Ticket done) && ReferenceEquals(done, ticket));
            if (!live) return false;
            ticket.NativeQuestState = currentState;
            return true;
        }

        /// <summary>
        /// True while the quest's request of this direction must not be sent again: the host's last answer was a refusal
        /// or none, and its wait has not ended. A quest and direction that never failed, or whose wait ended, is free.
        /// </summary>
        public bool IsInResendWait(string questId, bool start, long nowTicks, object saveToken)
        {
            return EnsureSave(saveToken) && !string.IsNullOrEmpty(questId) && resendWaits.TryGetValue(ResendKey(questId, start), out ResendWait wait) &&
                nowTicks < wait.EndsAt;
        }

        /// <summary>True when this quest and direction has used all of its requests of the session without a commit.</summary>
        public bool IsRequestLimitReached(string questId, bool start, object saveToken)
        {
            return EnsureSave(saveToken) && !string.IsNullOrEmpty(questId) &&
                requestsSent.TryGetValue(ResendKey(questId, start), out int sent) && sent >= MaximumRequestsPerQuestDirection;
        }

        /// <summary>
        /// Counts one request that was sent for the quest and direction, and returns how many have been sent since the
        /// last commit. The table is bounded like the waits: a quest the table has no room for is not counted.
        /// </summary>
        public int NoteRequestSent(string questId, bool start, object saveToken)
        {
            if (!EnsureSave(saveToken) || string.IsNullOrEmpty(questId)) return 0;
            string key = ResendKey(questId, start);
            if (!requestsSent.TryGetValue(key, out int sent))
            {
                if (requestsSent.Count >= MaximumResendWaits) return 0;
                sent = 0;
            }
            requestsSent[key] = ++sent;
            return sent;
        }

        /// <summary>
        /// Records that the host did not commit the request of this quest and direction (it refused it, or gave no
        /// answer, or the request could not be sent). The next request waits 5 seconds from now; each further failure
        /// without a commit in between doubles the wait, up to 60 seconds. Waits are bounded: at the bound, ended waits
        /// are dropped first, and a failure that still finds the table full is not recorded.
        /// </summary>
        public void NoteNotCommitted(string questId, bool start, long nowTicks, object saveToken,
            object ownerToken = null)
        {
            if (!EnsureSave(saveToken) || string.IsNullOrEmpty(questId))
                return;
            string key = ResendKey(questId, start);
            if (!resendWaits.TryGetValue(key, out ResendWait wait))
            {
                if (resendWaits.Count >= MaximumResendWaits)
                {
                    var ended = new List<string>();
                    foreach (KeyValuePair<string, ResendWait> pair in resendWaits)
                        if (nowTicks >= pair.Value.EndsAt)
                            ended.Add(pair.Key);
                    foreach (string endedKey in ended)
                        resendWaits.Remove(endedKey);
                    if (resendWaits.Count >= MaximumResendWaits)
                        return;
                }
                wait = new ResendWait { Length = FirstResendWaitTicks / 2L };
                resendWaits[key] = wait;
            }

            wait.Length = Math.Min(MaximumResendWaitTicks, wait.Length * 2L);
            wait.EndsAt = nowTicks + wait.Length;
            wait.OwnerToken = ownerToken;
        }

        /// <summary>
        /// Records one request about to be sent. Null when the id or the save token is empty, a request for the same quest
        /// is already waiting in this save, or the tables are full: the caller then sends nothing.
        /// </summary>
        public Ticket Begin(string questId, bool start, bool succeeded, object saveToken)
        {
            if (string.IsNullOrEmpty(questId) || !EnsureSave(saveToken))
                return null;
            // A request left waiting by another save can never be answered into this one: it is forgotten, so it cannot
            // hold the quest's requests for the rest of the session.
            if (waiting.TryGetValue(questId, out Ticket stale) && !ReferenceEquals(stale.SaveToken, saveToken))
                waiting.Remove(questId);
            if (waiting.ContainsKey(questId))
                return null;
            if (!settled.ContainsKey(questId) && waiting.Count + settled.Count >= MaximumTrackedQuests)
                return null;
            var ticket = new Ticket(questId, start, succeeded, generation, saveToken);
            waiting[questId] = ticket;
            return ticket;
        }

        /// <summary>
        /// Forgets a request that could not be sent. A failed send keeps the wait that follows it
        /// (<paramref name="keepResendWait"/>): only a commit or a session reset clears a wait, so each further failure
        /// doubles it instead of restarting it.
        /// </summary>
        public void Cancel(Ticket ticket, object ownerToken = null, bool keepResendWait = false)
        {
            if (ticket == null) return;
            if (waiting.TryGetValue(ticket.QuestId, out Ticket current) && ReferenceEquals(current, ticket))
                waiting.Remove(ticket.QuestId);
            if (!ticket.NativeUsed && settled.TryGetValue(ticket.QuestId, out Ticket done) &&
                ReferenceEquals(done, ticket))
                settled.Remove(ticket.QuestId);
            if (ReferenceEquals(scope, ticket)) scope = null;
            string key = ResendKey(ticket.QuestId, ticket.Start);
            if (!keepResendWait && resendWaits.TryGetValue(key, out ResendWait wait) &&
                ReferenceEquals(wait.OwnerToken, ownerToken) &&
                !waiting.ContainsKey(ticket.QuestId) && !settled.ContainsKey(ticket.QuestId))
                resendWaits.Remove(key);
        }

        /// <summary>Clears only the retry wait owned by one invalidated native-start candidate.</summary>
        public void CancelResendWait(string questId, bool start, object ownerToken, object saveToken)
        {
            if (saveToken == null || !ReferenceEquals(currentSaveToken, saveToken) ||
                string.IsNullOrEmpty(questId)) return;
            string key = ResendKey(questId, start);
            if (resendWaits.TryGetValue(key, out ResendWait wait) &&
                ReferenceEquals(wait.OwnerToken, ownerToken))
                resendWaits.Remove(key);
        }

        /// <summary>Binds an end request to the exact native queue/list entry that the member held before sending.</summary>
        public bool BindNativeEnd(Ticket ticket, object questSystem, object questState, bool queued)
        {
            if (!IsWaiting(ticket, ticket?.SaveToken) || ticket.Start || questSystem == null || questState == null ||
                ticket.NativeQuestSystem != null || ticket.NativeQuestState != null)
                return false;
            ticket.NativeQuestSystem = questSystem;
            ticket.NativeQuestState = questState;
            ticket.NativeEndQueued = queued;
            return true;
        }

        /// <summary>Binds a start request to the exact native queue item or direct definition it held before sending.</summary>
        public bool BindNativeStart(Ticket ticket, object questSystem, object questDefinition, bool queued,
            object lifetime = null)
        {
            if (!IsWaiting(ticket, ticket?.SaveToken) || !ticket.Start || questSystem == null || questDefinition == null ||
                ticket.NativeQuestSystem != null || ticket.NativeQuestDefinition != null)
                return false;
            ticket.NativeQuestSystem = questSystem;
            ticket.NativeQuestDefinition = questDefinition;
            ticket.NativeStartQueued = queued;
            ticket.NativeStartLifetime = lifetime;
            return true;
        }

        /// <summary>True while the request waits for its answer, in the session and save it was made under.</summary>
        public bool IsWaiting(Ticket ticket, object saveToken)
        {
            return EnsureSave(saveToken) && ticket != null && ticket.Generation == generation &&
                ReferenceEquals(ticket.SaveToken, saveToken) &&
                waiting.TryGetValue(ticket.QuestId, out Ticket current) && ReferenceEquals(current, ticket);
        }

        public bool IsWaitingForQuest(string questId, object saveToken)
        {
            return EnsureSave(saveToken) && !string.IsNullOrEmpty(questId) &&
                waiting.TryGetValue(questId, out Ticket current) && current.Generation == generation &&
                ReferenceEquals(current.SaveToken, saveToken);
        }

        /// <summary>
        /// Reads one answer. A waiting request is ended by its first answer; any later answer, a replayed one, or one from
        /// an earlier session or save finds nothing waiting and returns Nothing. A committed end runs the native end only
        /// when the answer's state names the outcome the host committed (Succeeded or Failed). A committed end whose state
        /// names no outcome runs nothing: the host's announcement then applies on the observer path, once.
        /// </summary>
        public AnswerStep Answer(Ticket ticket, bool answered, bool committed, byte committedState, object saveToken)
        {
            if (!IsWaiting(ticket, saveToken))
                return AnswerStep.Nothing;
            waiting.Remove(ticket.QuestId);
            // The host moved this quest and direction: a commit of this request, or of someone else's that this
            // member's announcement held. Either way a wait from an earlier failure no longer applies.
            if ((answered && committed) || ticket.HasHeldAnnouncement)
            {
                resendWaits.Remove(ResendKey(ticket.QuestId, ticket.Start));
                requestsSent.Remove(ResendKey(ticket.QuestId, ticket.Start));
            }
            if (answered && committed && CommittedOutcomeOf(ticket, committedState, out bool succeeded))
            {
                ticket.CommittedSucceeded = succeeded;
                settled[ticket.QuestId] = ticket;
                return AnswerStep.RunNative;
            }
            return ticket.HasHeldAnnouncement ? AnswerStep.ApplyHeldAnnouncement : AnswerStep.Nothing;
        }

        /// <summary>
        /// The outcome a committed answer names. A start names none and is always known. An end is known only from the
        /// ledger's Succeeded or Failed state; any other state is unusable.
        /// </summary>
        public static bool CommittedOutcomeOf(Ticket ticket, byte committedState, out bool succeeded)
        {
            succeeded = false;
            if (ticket.Start)
                return true;
            if (committedState == (byte)QuestLifecycleState.Succeeded)
            {
                succeeded = true;
                return true;
            }
            return committedState == (byte)QuestLifecycleState.Failed;
        }

        /// <summary>
        /// True when this member's own request covers the host's announcement of the quest: it is not applied on the
        /// observer path here. A waiting request holds the announcement (for a refusal); a settled request absorbs it, and
        /// so does any repeat of it. An announcement of the other kind (start against end) ends the settled record and
        /// is applied as any other.
        /// </summary>
        public bool AbsorbAnnouncement(string questId, bool start, bool succeeded)
        {
            return AbsorbAnnouncement(questId, start, succeeded, currentSaveToken);
        }

        public bool AbsorbAnnouncement(string questId, bool start, bool succeeded, object saveToken)
        {
            if (!EnsureSave(saveToken) || string.IsNullOrEmpty(questId))
                return false;
            if (waiting.TryGetValue(questId, out Ticket pending) && pending.Start == start)
            {
                pending.HasHeldAnnouncement = true;
                pending.HeldSucceeded = succeeded;
                return true;
            }
            if (settled.TryGetValue(questId, out Ticket done))
            {
                if (done.Start == start)
                    return true;
                settled.Remove(questId);
            }
            return false;
        }

        /// <summary>
        /// Opens the one native call a settled, committed request allows. False when the request is not the settled one of
        /// the current session and save, a scope is already open, or its call already ran.
        /// </summary>
        public bool OpenNativeScope(Ticket ticket, object saveToken)
        {
            if (!EnsureSave(saveToken) || scope != null || ticket == null || ticket.NativeUsed || ticket.Generation != generation ||
                !ReferenceEquals(ticket.SaveToken, saveToken) ||
                !settled.TryGetValue(ticket.QuestId, out Ticket done) || !ReferenceEquals(done, ticket))
                return false;
            scope = ticket;
            return true;
        }

        /// <summary>
        /// The prefix's test: true for exactly one call, the native start or end the open scope allows, for its quest
        /// and, for an end, its outcome. Every other call is stopped as before.
        /// </summary>
        public bool AllowNativeCall(string questId, bool start, bool succeeded)
        {
            Ticket allowed = scope;
            if (allowed == null || allowed.NativeUsed || allowed.Start != start ||
                !string.Equals(allowed.QuestId, questId, StringComparison.Ordinal) ||
                (!start && allowed.CommittedSucceeded != succeeded))
                return false;
            allowed.NativeUsed = true;
            return true;
        }

        /// <summary>True when an approved end may enter its exact native outer path without consuming the EndQuest call.</summary>
        public bool IsApprovedNativeEndPath(object questSystem, object questState, bool queued, object saveToken)
        {
            Ticket allowed = scope;
            return allowed != null && !allowed.NativeUsed && !allowed.Start && allowed.Generation == generation &&
                ReferenceEquals(allowed.SaveToken, saveToken) && ReferenceEquals(allowed.NativeQuestSystem, questSystem) &&
                ReferenceEquals(allowed.NativeQuestState, questState) && allowed.NativeEndQueued == queued;
        }

        /// <summary>Finds a committed start that has not consumed its native call on this exact quest and definition.</summary>
        public bool TryGetCommittedNativeStart(string questId, object questSystem, object questDefinition, bool queued,
            object saveToken, out Ticket ticket)
        {
            ticket = null;
            if (!EnsureSave(saveToken) || string.IsNullOrEmpty(questId) || questSystem == null || questDefinition == null ||
                !settled.TryGetValue(questId, out Ticket candidate) || !candidate.Start || candidate.NativeUsed ||
                candidate.Generation != generation || !ReferenceEquals(candidate.SaveToken, saveToken) ||
                !ReferenceEquals(candidate.NativeQuestSystem, questSystem) ||
                !ReferenceEquals(candidate.NativeQuestDefinition, questDefinition) || candidate.NativeStartQueued != queued)
                return false;
            ticket = candidate;
            return true;
        }

        /// <summary>
        /// Finds a committed end whose native call was not consumed yet. A queued end can remain settled when native
        /// processing was temporarily blocked by another quest script; a later queue tick may resume only that same
        /// QuestSystem and QuestState in the same save and queue mode.
        /// </summary>
        public bool TryGetCommittedNativeEnd(string questId, object questSystem, object questState, bool queued,
            object saveToken, out Ticket ticket)
        {
            ticket = null;
            if (!EnsureSave(saveToken) || string.IsNullOrEmpty(questId) || questSystem == null || questState == null ||
                !settled.TryGetValue(questId, out Ticket candidate) || candidate.Start || candidate.NativeUsed ||
                candidate.Generation != generation || !ReferenceEquals(candidate.SaveToken, saveToken) ||
                !ReferenceEquals(candidate.NativeQuestSystem, questSystem) ||
                !ReferenceEquals(candidate.NativeQuestState, questState) || candidate.NativeEndQueued != queued)
                return false;
            ticket = candidate;
            return true;
        }

        /// <summary>Finds a settled end for the exact state, regardless of its original force/queue entry.</summary>
        public bool TryGetCommittedNativeEnd(string questId, object questSystem, object questState,
            object saveToken, out Ticket ticket)
        {
            return TryGetCommittedNativeEnd(questId, questSystem, questState, queued: false, saveToken, out ticket);
        }

        /// <summary>The EndQuest prefix's one-use authorization, bound to both native object identities.</summary>
        public bool AllowNativeEndCall(string questId, bool succeeded, object questSystem, object questState,
            object saveToken)
        {
            Ticket allowed = scope;
            if (!EnsureSave(saveToken) || allowed == null || allowed.NativeUsed || allowed.Start || allowed.Generation != generation ||
                !ReferenceEquals(allowed.SaveToken, saveToken) ||
                !ReferenceEquals(allowed.NativeQuestSystem, questSystem) ||
                !ReferenceEquals(allowed.NativeQuestState, questState) ||
                !string.Equals(allowed.QuestId, questId, StringComparison.Ordinal) ||
                allowed.CommittedSucceeded != succeeded)
                return false;
            allowed.NativeUsed = true;
            return true;
        }

        /// <summary>The StartQuest prefix's one-use authorization for the exact bound native definition and save.</summary>
        public bool AllowNativeStartCall(string questId, object questSystem, object questDefinition, object saveToken)
        {
            Ticket allowed = scope;
            if (!EnsureSave(saveToken) || allowed == null || allowed.NativeUsed || !allowed.Start || allowed.Generation != generation ||
                !ReferenceEquals(allowed.SaveToken, saveToken) || !ReferenceEquals(allowed.NativeQuestSystem, questSystem) ||
                !ReferenceEquals(allowed.NativeQuestDefinition, questDefinition) ||
                !string.Equals(allowed.QuestId, questId, StringComparison.Ordinal))
                return false;
            allowed.NativeUsed = true;
            return true;
        }

        /// <summary>Closes the scope. The game calls this in a finally, after the native call returns or throws.</summary>
        public void CloseNativeScope()
        {
            scope = null;
        }

        /// <summary>
        /// Ends the session: every waiting and settled request and every resend wait is forgotten, and any answer that
        /// comes later finds nothing.
        /// </summary>
        public void Reset()
        {
            generation++;
            waiting.Clear();
            settled.Clear();
            resendWaits.Clear();
            requestsSent.Clear();
            scope = null;
            currentSaveToken = null;
        }
    }
}
