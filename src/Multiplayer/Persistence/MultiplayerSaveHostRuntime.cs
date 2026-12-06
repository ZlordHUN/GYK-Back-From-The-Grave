using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The host's own game while a multiplayer save is taken (Phase A slice NP3): its input and game
    /// time stop and the saving icon shows for everyone, and everything it changed is put back. The
    /// production implementation changes only what it finds enabled and gives back only that; a call to
    /// <see cref="Release"/> after a freeze that was never entered, or a second one, does nothing.
    /// </summary>
    internal interface IHostLocalFreeze
    {
        /// <summary>False, and nothing frozen, when the host's world cannot be held now.</summary>
        bool TryEnter(out string refusal);

        /// <summary>Thaws exactly what <see cref="TryEnter"/> froze. Safe to repeat.</summary>
        void Release();
    }

    /// <summary>
    /// The round's freeze: the host's own game through <see cref="IHostLocalFreeze"/> and, at the thaw, the
    /// cut-released frame to every other player. The other players freeze on the ask and thaw on this
    /// frame (slice NP4); the host's asks go out after <see cref="TryEnter"/> returned, and the thaw
    /// goes out from <see cref="Release"/>, so a round that exits at any step sends exactly one thaw
    /// for every freeze it entered, after the host itself has been thawed.
    /// </summary>
    internal sealed class MultiplayerSaveRoundFreeze : IHostCheckpointFreeze
    {
        private readonly IHostLocalFreeze local;
        private readonly Action<Guid, IReadOnlyList<ulong>> thawOthers;
        private IReadOnlyList<ulong> roster = new ulong[0];

        internal MultiplayerSaveRoundFreeze(IHostLocalFreeze localFreeze,
            Action<Guid, IReadOnlyList<ulong>> thawTheOthers)
        {
            if (localFreeze == null) throw new ArgumentNullException(nameof(localFreeze));
            if (thawTheOthers == null) throw new ArgumentNullException(nameof(thawTheOthers));
            local = localFreeze;
            thawOthers = thawTheOthers;
        }

        public bool TryEnter(Guid roundId, IReadOnlyList<ulong> askedRoster, out string refusal)
        {
            roster = askedRoster == null ? new ulong[0] : new List<ulong>(askedRoster).ToArray();
            return local.TryEnter(out refusal);
        }

        public void Release(Guid roundId)
        {
            try { local.Release(); }
            finally { thawOthers(roundId, roster); }
        }
    }

    /// <summary>
    /// The host side of the multiplayer save, as one object per running host session (Phase A slice
    /// NP3). It is what a frame of opcode 132 reaches on the host, and what the save entry asks for a
    /// roster of more than the host:
    /// <list type="bullet">
    /// <item>Every frame goes through <see cref="MultiplayerSaveReceiveGate"/> first, with the context the
    /// caller read from the live session. A refused frame changes nothing and is logged through a bounded
    /// throttle. An upload chunk goes to the open round's collector and a completed body to the round's
    /// offer; a save request goes to the request ledger and then, through the round, to the
    /// coordinator.</item>
    /// <item>A request is served by one round at a time. The round asks every other player for its own
    /// body, freezes the host, collects, and hands the coordinator the bodies; the runtime pumps it once
    /// a frame, tells the requester how it went and thaws the other players at every exit.</item>
    /// <item>A request of another player is limited twice before the coordinator hears of it: the ledger
    /// allows one pending request per sender and one new request in ten seconds, and the runtime allows
    /// one saved round in five seconds for all of them, the coordinator's own interval for other
    /// players. The host's own save is never limited by either.</item>
    /// <item>Session end, the host's loss of the lobby and a change of the roster cancel an open round:
    /// the host is thawed first, then the interval hold and the writers' hold go, exactly once.</item>
    /// </list>
    /// Single-threaded: every call is on the main thread. The runtime can remain bound while the
    /// multi-member switch is off so it can cancel an already-open cut; the switch refuses new work.
    /// </summary>
    internal sealed class MultiplayerSaveHostRuntime
    {
        /// <summary>The least time between two rounds when another player asked for the later one.</summary>
        internal static long MinimumRequestedIntervalMilliseconds
            => HostCheckpointPolicy.Default.MinimumIntervalMilliseconds;

        private readonly HostCheckpointService service;
        private readonly IMultiplayerSaveHostPort port;
        private readonly MultiplayerSaveHostTransport transport;
        private readonly Func<long> nowMilliseconds;
        private readonly MultiplayerSaveFrameBudget budget = new MultiplayerSaveFrameBudget();
        private readonly MultiplayerSaveRequestLedger ledger = new MultiplayerSaveRequestLedger();
        private readonly MultiplayerSaveRefusalLog refusals;
        private HostCheckpointRecordRound round;
        private Pending pending;
        private long lastRoundOpenedMilliseconds;
        private bool anyRoundOpened;
        private bool retired;

        private MultiplayerSaveHostRuntime(HostCheckpointService hostService,
            IMultiplayerSaveHostPort hostPort, Func<long> clock)
        {
            service = hostService;
            port = hostPort;
            nowMilliseconds = clock;
            transport = new MultiplayerSaveHostTransport(hostPort);
            refusals = new MultiplayerSaveRefusalLog(hostPort.Log, clock);
        }

        /// <summary>
        /// Builds the runtime over a service whose record seam is the composite, enables the service's
        /// rounds with the lane's transport and the round freeze, and keeps the round for the pump. The
        /// clock is a monotonic millisecond counter; it defaults to the real one. False when the service
        /// would not enable rounds (it already has them, or a seam is missing).
        /// </summary>
        internal static bool TryCreate(HostCheckpointService service, IMultiplayerSaveHostPort port,
            IHostLocalFreeze localFreeze, IHostCheckpointIntervalGuard intervalGuard,
            HostCheckpointRoundPolicy roundPolicy, Func<long> clock, Func<Guid> roundIds,
            out MultiplayerSaveHostRuntime runtime)
            => TryCreate(service, port, localFreeze, intervalGuard, null, roundPolicy, clock, roundIds,
                out runtime);

        /// <summary>
        /// As above, with what the round does for each asked member right before that member's ask
        /// (the item hold's registry of lane preparers in production; optional).
        /// </summary>
        internal static bool TryCreate(HostCheckpointService service, IMultiplayerSaveHostPort port,
            IHostLocalFreeze localFreeze, IHostCheckpointIntervalGuard intervalGuard,
            IHostCheckpointAskPreparation askPreparation, HostCheckpointRoundPolicy roundPolicy,
            Func<long> clock, Func<Guid> roundIds, out MultiplayerSaveHostRuntime runtime)
        {
            runtime = null;
            if (service == null || port == null || localFreeze == null) return false;
            if (clock == null)
            {
                Stopwatch watch = Stopwatch.StartNew();
                clock = () => watch.ElapsedMilliseconds;
            }
            var made = new MultiplayerSaveHostRuntime(service, port, clock);
            var freeze = new MultiplayerSaveRoundFreeze(localFreeze, made.OnThaw);
            if (!service.TryEnableRounds(made.transport, freeze,
                    roundPolicy ?? HostCheckpointRoundPolicy.Default, clock, roundIds, intervalGuard,
                    askPreparation, out HostCheckpointRecordRound enabled))
                return false;
            made.round = enabled;
            runtime = made;
            return true;
        }

        internal HostCheckpointService Service => service;
        internal HostCheckpointRecordRound Round => round;
        internal MultiplayerSaveHostTransport Transport => transport;

        /// <summary>True from the moment a save is begun until its answer has been given.</summary>
        internal bool IsSaving => pending != null;

        internal bool IsRetired => retired;

        /// <summary>The senders the request ledger holds and the windows the frame budget holds, for diagnostics.</summary>
        internal int LedgerSenders => ledger.SenderCount;

        internal int BudgetWindows => budget.Count;

        internal int RefusalsLogged => refusals.Written;

        internal int RefusalsSuppressed => refusals.Suppressed;

        // ------------------------------------------------------------------------
        // The receive path (main thread)

        /// <summary>
        /// Judges one frame of the lane from the authenticated sender and acts on an admitted one. The
        /// context is read by the caller from the live session for this frame only. A refused frame
        /// returns its verdict and changes nothing.
        /// </summary>
        internal MultiplayerSaveReceiveVerdict Receive(ulong sender, byte[] data, int length,
            MultiplayerSaveReceiveContext context)
        {
            // With the multi-member switch off the lane reads nothing: no gate, no ledger, no round.
            if (retired || !HostCheckpointMultiMember.IsEnabled || context == null || !context.LocalIsHost)
            {
                refusals.Note(sender, "a frame was refused: this peer is not hosting a save");
                return MultiplayerSaveReceiveVerdict.NoSession;
            }
            MultiplayerSaveReceiveVerdict verdict = MultiplayerSaveReceiveGate.TryAdmit(sender, data,
                length, context, budget, nowMilliseconds(),
                out MultiplayerSaveMessageCodec.Frame frame);
            if (verdict != MultiplayerSaveReceiveVerdict.Routed)
            {
                refusals.Note(sender, "a frame from " + sender.ToString(CultureInfo.InvariantCulture) +
                    " was refused: " + verdict);
                return verdict;
            }
            // The gate asks the lobby about the sender, and those answers can re-enter
            // session setup. Re-read the live session before any collector, ledger or
            // round state changes; a frame judged against a replaced session is stale.
            if (!port.TryReadSession(out MultiplayerSaveSession live) || live == null ||
                !live.Equals(context.Session))
            {
                refusals.Note(sender, "a frame from " + sender.ToString(CultureInfo.InvariantCulture) +
                    " was refused: the session changed while it was judged");
                return MultiplayerSaveReceiveVerdict.NoSession;
            }
            try
            {
                switch (frame.Kind)
                {
                    case MultiplayerSaveMessageKind.Upload:
                        OnUpload(sender, frame);
                        break;
                    case MultiplayerSaveMessageKind.SaveRequest:
                        OnSaveRequest(sender, frame);
                        break;
                    default:
                        // The gate admits only the kinds the host reads; anything else is a gap.
                        refusals.Note(sender, "the host does not read a " + frame.Kind + " frame");
                        break;
                }
            }
            catch (Exception ex)
            {
                refusals.Note(sender, "a " + frame.Kind + " frame failed: " + ex.GetType().Name);
            }
            return verdict;
        }

        private void OnUpload(ulong sender, MultiplayerSaveMessageCodec.Frame frame)
        {
            MultiplayerSaveChunkVerdict chunk = transport.AcceptChunk(sender, frame,
                out MultiplayerSaveCompletedUpload completed);
            if (chunk == MultiplayerSaveChunkVerdict.Accepted) return;
            if (chunk != MultiplayerSaveChunkVerdict.Completed || completed == null)
            {
                refusals.Note(sender, "an upload chunk from " + sender.ToString(CultureInfo.InvariantCulture) +
                    " was refused: " + chunk);
                return;
            }
            if (!HostCheckpointRoundWire.TryCreateUploadedBody(sender, completed,
                    out HostCheckpointUploadedBody upload))
            {
                refusals.Note(sender, "a completed upload could not be offered to the round");
                return;
            }
            HostCheckpointOffer offer = round.Offer(upload);
            if (offer != HostCheckpointOffer.Accepted)
                refusals.Note(sender, "a body from " + sender.ToString(CultureInfo.InvariantCulture) +
                    " was refused by the round: " + offer);
        }

        private void OnSaveRequest(ulong sender, MultiplayerSaveMessageCodec.Frame frame)
        {
            long now = nowMilliseconds();
            MultiplayerSaveRequestVerdict verdict = ledger.Admit(sender, frame.RequestId, now,
                out MultiplayerSaveResult replay, out uint retryAfter);
            switch (verdict)
            {
                case MultiplayerSaveRequestVerdict.New:
                    BeginRemoteRequest(sender, frame, now);
                    return;
                case MultiplayerSaveRequestVerdict.Replay:
                    // What the ledger recorded, again; nothing if it recorded nothing yet.
                    if (replay != null) transport.TrySendResult(sender, frame.RequestId, replay);
                    return;
                case MultiplayerSaveRequestVerdict.SenderPending:
                    if (MultiplayerSaveResult.TryBusy(HostCheckpointReason.InFlight, retryAfter,
                            out MultiplayerSaveResult busy))
                        transport.TrySendResult(sender, frame.RequestId, busy);
                    return;
                case MultiplayerSaveRequestVerdict.TooSoon:
                    if (MultiplayerSaveResult.TryRejected(HostCheckpointReason.RateLimited, retryAfter,
                            out MultiplayerSaveResult soon))
                        transport.TrySendResult(sender, frame.RequestId, soon);
                    return;
                default:
                    refusals.Note(sender, "a save request from " + sender.ToString(CultureInfo.InvariantCulture) +
                        " was dropped: " + verdict);
                    return;
            }
        }

        // ------------------------------------------------------------------------
        // Beginning a save

        /// <summary>
        /// The host's own save, served by a round. Returns true when the round is open: the answer will
        /// come, once, from a later frame's pump. False means the save was answered at once
        /// (<paramref name="immediate"/>): nothing is frozen and nothing will be called.
        /// </summary>
        internal bool TryBeginHostSave(Action<TypedHostSaveAnswer> completed,
            out TypedHostSaveAnswer immediate)
            => TryBeginHostSave(Guid.Empty, completed, out immediate);

        /// <summary>
        /// The host's own save as a round, as above. A non-empty <paramref name="newCampaignId"/>
        /// saves it as that separate new campaign (a named save that keeps every other save): the
        /// players are asked for their characters exactly as for any save, and the running
        /// campaign is not written.
        /// </summary>
        internal bool TryBeginHostSave(Guid newCampaignId, Action<TypedHostSaveAnswer> completed,
            out TypedHostSaveAnswer immediate)
        {
            immediate = null;
            if (completed == null) throw new ArgumentNullException(nameof(completed));
            if (retired || !HostCheckpointMultiMember.IsEnabled)
            {
                immediate = TypedHostSaveAnswer.NotSaved(
                    "saving with other players is not available yet");
                return false;
            }
            HostCheckpointRoundResult answer;
            HostCheckpointRequest request = null;
            if (!port.TryReadSession(out MultiplayerSaveSession session) || session == null ||
                !(newCampaignId == Guid.Empty
                    ? HostCheckpointRequest.TryCreate(session.HostSteamId,
                        HostCheckpointRoundWire.SessionIdOf(session), out request)
                    : HostCheckpointRequest.TryCreateNewCampaign(session.HostSteamId,
                        HostCheckpointRoundWire.SessionIdOf(session), newCampaignId, out request)))
            {
                immediate = TypedHostSaveAnswer.NotSaved("the session could not be read",
                    "the session could not be read");
                return false;
            }
            var job = new Pending(request, session.HostSteamId, Guid.Empty, completed);
            if (!Begin(job, out answer))
            {
                immediate = HostCheckpointService.ClassifyRound(answer, port.NameOf);
                return false;
            }
            return true;
        }

        /// <summary>
        /// The host's choice for a save another player asked for (the product supplies it: such a
        /// save is an automatic one and goes to the Auto Save). With none, the running campaign is
        /// saved, as before.
        /// </summary>
        internal IMultiplayerSaveRequestPolicy RequestPolicy { get; set; }

        private void BeginRemoteRequest(ulong requester, MultiplayerSaveMessageCodec.Frame frame, long now)
        {
            if (!HostCheckpointRoundWire.TryCreateRequest(requester, frame,
                    out HostCheckpointRequest request))
            {
                EndRemote(requester, frame.RequestId, HostCheckpointRoundResult.Answered(
                    HostCheckpointResult.Rejected(HostCheckpointReason.InvalidRequest), Guid.Empty), now);
                return;
            }
            // The coordinator's own interval, for requests of other players: one saved round in five
            // seconds for all of them together. The host's own save never waits for it.
            if (anyRoundOpened)
            {
                long since = Elapsed(now, lastRoundOpenedMilliseconds);
                if (since < MinimumRequestedIntervalMilliseconds)
                {
                    EndRemote(requester, frame.RequestId, HostCheckpointRoundResult.Answered(
                        HostCheckpointResult.Rejected(HostCheckpointReason.RateLimited,
                            MinimumRequestedIntervalMilliseconds - since), Guid.Empty), now);
                    return;
                }
            }
            // Where the save goes is chosen only for a request that may open a round.
            IMultiplayerSaveRequestPolicy policy = RequestPolicy;
            object begun = null;
            Guid newCampaignId = Guid.Empty;
            if (policy != null)
            {
                try { begun = policy.BeginRequestedSave(out newCampaignId); }
                catch (Exception ex)
                {
                    port.Log("[MultiplayerSave] the save's place could not be chosen, so the running " +
                        "campaign is saved: " + ex.GetType().Name);
                    begun = null;
                    newCampaignId = Guid.Empty;
                }
            }
            if (newCampaignId != Guid.Empty)
            {
                if (!HostCheckpointRequest.TryCreateNewCampaign(request.RequesterSteamId,
                        request.SessionId, newCampaignId, out HostCheckpointRequest asNew))
                {
                    EndPolicy(policy, begun, null);
                    EndRemote(requester, frame.RequestId, HostCheckpointRoundResult.Answered(
                        HostCheckpointResult.Rejected(HostCheckpointReason.InvalidRequest), Guid.Empty), now);
                    return;
                }
                request = asNew;
            }
            var job = new Pending(request, requester, frame.RequestId, null)
            {
                Policy = policy,
                PolicyBegun = begun
            };
            if (!Begin(job, out HostCheckpointRoundResult answer))
            {
                EndPolicy(job, answer);
                EndRemote(requester, frame.RequestId, answer, now);
            }
            else
            {
                // The round is open: the requester is told so, and told how it ended later.
                if (MultiplayerSaveResult.TryStarted(out MultiplayerSaveResult started))
                {
                    ledger.Record(requester, frame.RequestId, started, now);
                    transport.TrySendResult(requester, frame.RequestId, started);
                }
            }
        }

        // Opens the round for one job. False: the job was answered at once (answer) and no round is
        // open. True: the round is open and the job is the one pending save.
        private bool Begin(Pending job, out HostCheckpointRoundResult answer)
        {
            answer = null;
            if (service.RecoveryRequired)
            {
                answer = HostCheckpointRoundResult.Failed(HostCheckpointRoundCause.RecoveryRequired,
                    Guid.Empty, null, "an earlier save was interrupted");
                return false;
            }
            if (pending != null)
            {
                answer = HostCheckpointRoundResult.Answered(
                    HostCheckpointResult.Busy(HostCheckpointReason.InFlight), Guid.Empty);
                return false;
            }
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (round.TryOpen(job.Request, out answer))
                {
                    pending = job;
                    lastRoundOpenedMilliseconds = nowMilliseconds();
                    anyRoundOpened = true;
                    answer = null;
                    return true;
                }
                // A committed head that still owed its native slot was completed instead of captured:
                // that is not a save of this moment, so the same request is made once more for it.
                if (attempt == 0 && CompletedAnOwedSlot(answer)) continue;
                break;
            }
            service.NoteRoundResult(answer);
            LogRefusedPreparation(answer);
            return false;
        }

        private static bool CompletedAnOwedSlot(HostCheckpointRoundResult answer)
            => answer != null && answer.Kind == HostCheckpointRoundResultKind.Answered &&
               answer.Coordinator != null && answer.Coordinator.IsAccepted &&
               answer.Coordinator.CompletedPendingMaterialization;

        // ------------------------------------------------------------------------
        // The pump, the cancels and the end of a session (main thread)

        /// <summary>One frame of the open round: the deadline, the census, the head, and the end.</summary>
        internal void Pump()
        {
            if (retired || round == null) return;
            if (!HostCheckpointMultiMember.IsEnabled)
            {
                CancelRound(HostCheckpointAbortReason.Cancelled);
                return;
            }
            HostCheckpointRoundResult result = round.Step();
            if (result != null) OnRoundEnded(result);
        }

        /// <summary>
        /// A player was released from the lobby: what the ledger and the budget remember of it goes, and
        /// an open round that asked it ends at once instead of at its next step.
        /// </summary>
        internal void OnPeerLeft(ulong steamId)
        {
            if (steamId == 0UL) return;
            if (!HostCheckpointMultiMember.IsEnabled)
                CancelRound(HostCheckpointAbortReason.Cancelled);
            ledger.Forget(steamId);
            budget.Forget(steamId);
            if (round != null && round.Includes(steamId)) CancelRound(HostCheckpointAbortReason.Cancelled);
        }

        /// <summary>The set of admitted players changed: an open round ends at once as cancelled.</summary>
        internal void OnRosterChanged() => CancelRound(HostCheckpointAbortReason.Cancelled);

        /// <summary>
        /// The setting blocks new work but cannot strand an already-open cut. It is cancelled through
        /// the same round result path as a roster change, which thaws everyone and releases each hold.
        /// </summary>
        internal void OnSettingDisabled()
        {
            if (!HostCheckpointMultiMember.IsEnabled)
                CancelRound(HostCheckpointAbortReason.Cancelled);
        }

        /// <summary>
        /// The session ended, or this peer stopped being its host: an open round is cancelled (the host
        /// thawed, the other players told, the holds released), the save entry that waits is answered
        /// as not saved, and everything the runtime remembers about the session goes.
        /// </summary>
        internal void Retire()
        {
            if (retired) return;
            CancelRound(HostCheckpointAbortReason.Shutdown);
            retired = true;
            try { service.Retire(); }
            finally
            {
                ledger.Clear();
                budget.Clear();
                refusals.Clear();
                transport.CloseRound();
            }
        }

        private void CancelRound(HostCheckpointAbortReason reason)
        {
            if (round == null) return;
            HostCheckpointRoundResult result = round.Cancel(reason);
            if (result != null) OnRoundEnded(result);
        }

        // The freeze's exit: the other players are thawed with the round's outcome, and the upload
        // collector is dropped with every partial body in it.
        private void OnThaw(Guid roundId, IReadOnlyList<ulong> roster)
        {
            try
            {
                HostCheckpointRoundResult last = round == null ? null : round.LastResult;
                MultiplayerSaveCutOutcome outcome =
                    last != null && last.RoundId == roundId && IsSavedHead(last)
                        ? MultiplayerSaveCutOutcome.Saved
                        : MultiplayerSaveCutOutcome.Failed;
                transport.SendCutReleased(roundId, roster, outcome);
                if (outcome == MultiplayerSaveCutOutcome.Saved) AnnounceSave(roster);
            }
            finally
            {
                transport.CloseRound();
            }
        }

        // Every player who did not ask for the save reads who did, by the lobby's name ("Alex saved the
        // game."); the requester reads its own answer, and the host reads the round's own line.
        private void AnnounceSave(IReadOnlyList<ulong> roster)
        {
            Pending job = pending;
            if (job == null || roster == null || !port.TryReadSession(out MultiplayerSaveSession session) ||
                session == null)
                return;
            ulong asked = job.HostCompleted != null ? session.HostSteamId : job.RequesterSteamId;
            var others = new List<ulong>(roster.Count);
            foreach (ulong member in roster)
                if (member != 0UL && member != session.HostSteamId && member != asked) others.Add(member);
            if (others.Count == 0) return;
            string name = MultiplayerSaveWording.NameOf(port.NameOf, asked);
            port.ChatToMembers(others, name + " saved the game.");
        }

        // A head that was committed is a save whatever happened to the host's native slot after it.
        private static bool IsSavedHead(HostCheckpointRoundResult result)
            => result.Kind == HostCheckpointRoundResultKind.Answered && result.Coordinator != null &&
               (result.Coordinator.IsAccepted ||
                result.Coordinator.Kind == HostCheckpointResultKind.Failed &&
                result.Coordinator.Head != null);

        // ------------------------------------------------------------------------
        // The end of a round

        private void OnRoundEnded(HostCheckpointRoundResult result)
        {
            Pending job = pending;
            pending = null;
            service.NoteRoundResult(result);
            EndPolicy(job, result);
            string text = ReasonLine(result);
            port.Log("[MultiplayerSave] round " + result.RoundId.ToString("N") + " ended: " +
                (result.Kind == HostCheckpointRoundResultKind.Answered
                    ? "answered " + (result.Coordinator == null ? "nothing" : result.Coordinator.Kind.ToString())
                    : "failed " + result.Cause) + DescribeAffected(result) + text);
            if (job == null) return;

            if (job.HostCompleted != null)
            {
                TypedHostSaveAnswer answer = HostCheckpointService.ClassifyRound(result, port.NameOf);
                try { job.HostCompleted(answer); }
                catch (Exception ex)
                {
                    port.Log("[MultiplayerSave] the save entry's completion failed: " + ex.GetType().Name);
                }
                return;
            }
            EndRemote(job.RequesterSteamId, job.RequestId, result, nowMilliseconds());
        }

        // The requester is told how it ended (and the answer is recorded for a repeated request); the
        // host reads one line when a round actually ran or failed to begin.
        private void EndRemote(ulong requester, Guid requestId, HostCheckpointRoundResult result, long now)
        {
            ulong host = port.TryReadSession(out MultiplayerSaveSession session) && session != null
                ? session.HostSteamId : 0UL;
            MultiplayerSaveResult wire;
            if (!HostCheckpointRoundWire.TryCreateResult(result, host, out wire) &&
                !MultiplayerSaveResult.TryFailed(HostCheckpointStage.Records, HostCheckpointCause.Fault,
                    HostCheckpointRoundCause.None, null, out wire))
                return;
            ledger.Record(requester, requestId, wire, now);
            transport.TrySendResult(requester, requestId, wire);
            if (TellsTheHost(result))
            {
                string name = MultiplayerSaveWording.NameOf(port.NameOf, requester);
                port.Chat(MultiplayerSaveWording.ForHost(name, result, port.NameOf));
            }
        }

        // Busy and rejected answers are the requester's business: they would let one player fill the
        // host's chat.
        private static bool TellsTheHost(HostCheckpointRoundResult result)
        {
            if (result == null) return false;
            if (result.Kind == HostCheckpointRoundResultKind.Failed) return true;
            return result.Coordinator != null &&
                   (result.Coordinator.Kind == HostCheckpointResultKind.Accepted ||
                    result.Coordinator.Kind == HostCheckpointResultKind.Failed);
        }

        private string ReasonLine(HostCheckpointRoundResult result)
        {
            string reason = MultiplayerSaveWording.Reason(result, port.NameOf);
            return reason.Length == 0 ? string.Empty : " (" + reason + ")";
        }

        // Ids belong in the log, not in the chat: who the round concerned, by id, for the person who
        // reads the log.
        private static string DescribeAffected(HostCheckpointRoundResult result)
        {
            if (result.MissingMemberCount == 0) return string.Empty;
            var ids = new List<string>(result.MissingMemberCount);
            foreach (ulong id in result.CopyMissingMembers())
                ids.Add(id.ToString(CultureInfo.InvariantCulture));
            return " [" + string.Join(", ", ids) + "]";
        }

        // A lane that would not prepare a player ends the round while it opens, so the round never reaches
        // OnRoundEnded: the log says which player, which kind (a trade open, a station in use, a chest move not
        // settled) and the lane's own reason, for the person who reads the log. The chat has the plain words.
        private void LogRefusedPreparation(HostCheckpointRoundResult result)
        {
            if (result == null || result.Kind != HostCheckpointRoundResultKind.Failed ||
                result.AskBlock == SaveAskBlock.None)
                return;
            port.Log("[MultiplayerSave] the round was not opened: failed " + result.Cause + DescribeAffected(result) +
                " blocked by " + result.AskBlock +
                (string.IsNullOrEmpty(result.Detail) ? string.Empty : ": " + result.Detail));
        }

        private static long Elapsed(long now, long then)
        {
            long elapsed = now - then;
            return elapsed < 0L ? 0L : elapsed;
        }

        // The policy's save of a job ends once, with whether the save it went to was written.
        private void EndPolicy(Pending job, HostCheckpointRoundResult result)
        {
            if (job == null || job.Policy == null) return;
            IMultiplayerSaveRequestPolicy policy = job.Policy;
            object begun = job.PolicyBegun;
            job.Policy = null;
            job.PolicyBegun = null;
            EndPolicy(policy, begun, result);
        }

        private void EndPolicy(IMultiplayerSaveRequestPolicy policy, object begun,
            HostCheckpointRoundResult result)
        {
            if (policy == null) return;
            bool saved = result != null && result.IsAccepted && result.Coordinator != null &&
                !result.Coordinator.Coalesced && !result.Coordinator.CompletedPendingMaterialization;
            try { policy.EndRequestedSave(begun, saved); }
            catch (Exception ex)
            {
                port.Log("[MultiplayerSave] the end of the save could not be recorded: " + ex.GetType().Name);
            }
        }

        // The one save in flight: who asked, under which request id, and who is waiting for the answer.
        private sealed class Pending
        {
            internal readonly HostCheckpointRequest Request;
            internal readonly ulong RequesterSteamId;
            internal readonly Guid RequestId;
            internal readonly Action<TypedHostSaveAnswer> HostCompleted;
            internal IMultiplayerSaveRequestPolicy Policy;
            internal object PolicyBegun;

            internal Pending(HostCheckpointRequest request, ulong requester, Guid requestId,
                Action<TypedHostSaveAnswer> hostCompleted)
            {
                Request = request;
                RequesterSteamId = requester;
                RequestId = requestId;
                HostCompleted = hostCompleted;
            }
        }
    }

    /// <summary>
    /// The host's choice for a save another player asked for: the save it becomes, and what is
    /// recorded once it ended. Main thread only.
    /// </summary>
    internal interface IMultiplayerSaveRequestPolicy
    {
        /// <summary>
        /// Before the round for the save opens. <paramref name="newCampaignId"/> is empty to save the
        /// running campaign, or names the separate new campaign the save becomes. The value returned
        /// is handed back to <see cref="EndRequestedSave"/>.
        /// </summary>
        object BeginRequestedSave(out Guid newCampaignId);

        /// <summary>
        /// Once for every <see cref="BeginRequestedSave"/>: <paramref name="saved"/> is true only when
        /// the save it chose was written by this round.
        /// </summary>
        void EndRequestedSave(object begun, bool saved);
    }
}
