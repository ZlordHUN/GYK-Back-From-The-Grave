using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Everything the member side of the multiplayer save needs from the game, as one port (Phase A
    /// slice NP4): the session this peer is a member of, the reliable stream to the host, the capture of
    /// this member's own character body, the lobby's names, the chat and the log. The production
    /// implementation binds it to the Steam transport and the joiner profile; the tests supply a double.
    /// </summary>
    internal interface IMultiplayerSaveClientPort
    {
        /// <summary>
        /// The session this peer is a member of now, as every frame of the lane names it, and this
        /// peer's own actor. False when there is none (this peer is the host, or has no accepted
        /// session, or its world generation is not active).
        /// </summary>
        bool TryReadSession(out MultiplayerSaveSession session, out ulong localActorSteamId);

        /// <summary>
        /// Puts one encoded lane frame on the reliable, ordered stream to the host.
        /// <paramref name="stillCurrent"/> is asked again before the bytes leave.
        /// </summary>
        bool TrySendToHost(byte[] frame, Func<bool> stillCurrent);

        /// <summary>
        /// Captures this member's own live character under its own custody and returns the canonical
        /// body at exactly <paramref name="expectedRevision"/>. False, with a reason for the log, when
        /// it cannot be proven; nothing is returned that was not captured now.
        /// </summary>
        bool TryProduceBody(ulong expectedRevision, Func<bool> stillCurrent, out byte[] body,
            out string refusal);

        /// <summary>A player's name as the lobby shows it; null or empty when it has none.</summary>
        string NameOf(ulong steamId);

        /// <summary>One system line in this player's chat.</summary>
        void Chat(string line);

        void Log(string line);
    }

    /// <summary>How one save this member asked for ended, for the game's own feedback.</summary>
    internal enum MultiplayerSaveClientOutcome : byte
    {
        /// <summary>The host committed the save.</summary>
        Saved = 1,

        /// <summary>The host was busy with another save.</summary>
        Busy,

        /// <summary>The host refused the request (too soon, or for a reason it named).</summary>
        Rejected,

        /// <summary>The save started and was cancelled; nothing was committed.</summary>
        Cancelled,

        /// <summary>The host did not answer in time; this member stopped waiting.</summary>
        GaveUp,

        /// <summary>The request could not be put on the stream.</summary>
        NotSent,

        /// <summary>The session ended before the host answered.</summary>
        SessionEnded
    }

    /// <summary>
    /// The member side of the multiplayer save (Phase A slice NP4), one object per running client
    /// session. It is what a frame of opcode 132 that only a member reads reaches (through
    /// <see cref="MultiplayerSaveClientSide"/> and its gate), and what a member's own save action asks:
    /// <list type="bullet">
    /// <item>An ask names this member, the round, the exact parent head and the revision its record will
    /// have. The member freezes (input and game time, the saving icon), captures its own character body
    /// at exactly that revision and uploads it in the chunks of the codec, echoing the ask's binding. A
    /// member that cannot produce the body sends nothing it cannot prove; the host's deadline handles
    /// it. A second ask for the round it is in, an ask of another round while frozen, an ask of a round
    /// that already ended, an ask for another member and an ask of another session each change
    /// nothing.</item>
    /// <item>The cut-released frame of the member's own round thaws it, whatever the outcome. A frame for
    /// any other round thaws nothing. A watchdog thaws after <see cref="WatchdogMilliseconds"/> if the
    /// frame never comes, and a session that is gone or replaced thaws at the next pump, at the end of
    /// the session or when the host leaves. Exactly one thaw per freeze.</item>
    /// <item>A save the member asks for is one request at a time: the answer is told in the game's own
    /// feedback (the caller's completion) and in one chat line. No first answer (Started or a refusal) within
    /// <see cref="FirstAnswerMilliseconds"/>, or no result within the ledger's expiry after Started, gives up with a line.</item>
    /// </list>
    /// Single-threaded: every call is on the main thread. Nothing here is reached with the multi-member
    /// switch off.
    /// </summary>
    internal sealed class MultiplayerSaveClientRuntime : IMultiplayerSaveClientHandler
    {
        /// <summary>A frozen member thaws on its own after this long without a cut-released frame.</summary>
        internal const long WatchdogMilliseconds = 30L * 1000L;

        /// <summary>
        /// The longest a request waits for the host's first answer (Started or a refusal). The host answers at
        /// once; when it drops a request silently this is how soon the member's save ends, the game's save
        /// callback is released and the wake-up screen goes.
        /// </summary>
        internal const long FirstAnswerMilliseconds = 10L * 1000L;

        /// <summary>A started request waits for its result this long (from the request), as long as the host's ledger holds it.</summary>
        internal const long RequestExpiryMilliseconds = MultiplayerSaveRequestLedger.PendingTimeoutMilliseconds;

        private const int RememberedRounds = 8;

        private readonly IMultiplayerSaveClientPort port;
        private readonly IHostLocalFreeze freeze;
        private readonly Func<long> nowMilliseconds;
        private readonly Func<Guid> requestIds;
        private readonly Queue<Guid> endedRounds = new Queue<Guid>();

        private bool frozen;
        private Guid frozenRound;
        private MultiplayerSaveSession frozenSession;
        private long frozenAtMilliseconds;
        private int freezes;
        private int thaws;
        private Request request;

        internal MultiplayerSaveClientRuntime(IMultiplayerSaveClientPort clientPort,
            IHostLocalFreeze localFreeze, Func<long> clock, Func<Guid> requestIdSource)
        {
            if (clientPort == null) throw new ArgumentNullException(nameof(clientPort));
            if (localFreeze == null) throw new ArgumentNullException(nameof(localFreeze));
            if (clock == null) throw new ArgumentNullException(nameof(clock));
            port = clientPort;
            freeze = localFreeze;
            nowMilliseconds = clock;
            requestIds = requestIdSource ?? Guid.NewGuid;
        }

        /// <summary>True from the moment an ask froze this member until it was thawed.</summary>
        internal bool IsFrozen => frozen;

        /// <summary>The round this member is frozen for; empty when it is not.</summary>
        internal Guid FrozenRound => frozen ? frozenRound : Guid.Empty;

        internal int FreezeCount => freezes;

        internal int ThawCount => thaws;

        /// <summary>True while a save this member asked for has not been answered.</summary>
        internal bool IsRequesting => request != null;

        // ------------------------------------------------------------------------
        // The frames of the host (main thread, after the gate)

        public void Handle(ulong hostSteamId, MultiplayerSaveMessageCodec.Frame frame)
        {
            if (frame == null) return;
            switch (frame.Kind)
            {
                case MultiplayerSaveMessageKind.Ask:
                    OnAsk(hostSteamId, frame);
                    break;
                case MultiplayerSaveMessageKind.CutReleased:
                    OnCutReleased(hostSteamId, frame);
                    break;
                case MultiplayerSaveMessageKind.SaveResult:
                    OnResult(hostSteamId, frame);
                    break;
                default:
                    port.Log("[MultiplayerSave] dropped a " + frame.Kind + " frame: a member does not read it");
                    break;
            }
        }

        private void OnAsk(ulong host, MultiplayerSaveMessageCodec.Frame ask)
        {
            if (!port.TryReadSession(out MultiplayerSaveSession session, out ulong local) || session == null ||
                !session.Equals(ask.Session) || session.HostSteamId != host)
            {
                port.Log("[MultiplayerSave] refused an ask: it is not for the session this peer is in");
                return;
            }
            if (ask.MemberSteamId != local || local == 0UL || local == session.HostSteamId)
            {
                port.Log("[MultiplayerSave] refused an ask: it names another player");
                return;
            }
            if (frozen)
            {
                port.Log(ask.RoundId == frozenRound
                    ? "[MultiplayerSave] ignored a repeated ask for the round this peer is already in"
                    : "[MultiplayerSave] refused an ask of another round while this peer is frozen");
                return;
            }
            if (endedRounds.Contains(ask.RoundId))
            {
                port.Log("[MultiplayerSave] refused an ask for a round that already ended");
                return;
            }

            string refusal;
            bool entered;
            try { entered = freeze.TryEnter(out refusal); }
            catch (Exception ex)
            {
                // A freeze that threw may have taken part of the world: give it back, once.
                SafeRelease();
                port.Log("[MultiplayerSave] the freeze for an ask failed: " + ex.GetType().Name);
                return;
            }
            if (!entered)
            {
                port.Log("[MultiplayerSave] this peer could not be frozen for an ask: " + refusal);
                return;
            }
            frozen = true;
            frozenRound = ask.RoundId;
            frozenSession = session;
            frozenAtMilliseconds = nowMilliseconds();
            freezes++;

            Upload(ask);
        }

        // Produces the body at exactly the asked revision and uploads it; anything unproven sends nothing
        // and leaves the member frozen until the cut-released frame, the host's deadline or the watchdog.
        private void Upload(MultiplayerSaveMessageCodec.Frame ask)
        {
            Guid round = ask.RoundId;
            MultiplayerSaveSession session = frozenSession;
            Func<bool> stillThisRound = () => frozen && frozenRound == round && IsCurrent(session);
            byte[] body;
            try
            {
                if (!port.TryProduceBody(ask.ExpectedRevision, stillThisRound, out body, out string why) ||
                    body == null || body.Length < 1 ||
                    body.Length > MultiplayerSaveMessageCodec.MaximumBodyBytes)
                {
                    port.Log("[MultiplayerSave] no body was sent for the ask: " +
                        (string.IsNullOrEmpty(why) ? "none could be produced" : why));
                    return;
                }
            }
            catch (Exception ex)
            {
                port.Log("[MultiplayerSave] producing the body failed: " + ex.GetType().Name);
                return;
            }
            if (!stillThisRound())
            {
                port.Log("[MultiplayerSave] the body was dropped: the round or the session changed while it was captured");
                return;
            }
            if (!MultiplayerSaveMessageCodec.Frame.TryCreateUploadChunks(ask, body,
                    out MultiplayerSaveMessageCodec.Frame[] chunks))
            {
                port.Log("[MultiplayerSave] the body could not be cut into chunks");
                return;
            }
            foreach (MultiplayerSaveMessageCodec.Frame chunk in chunks)
            {
                if (!MultiplayerSaveMessageCodec.TryEncode(chunk, out byte[] bytes) ||
                    !port.TrySendToHost(bytes, stillThisRound))
                {
                    port.Log("[MultiplayerSave] the upload stopped: a chunk could not be sent");
                    return;
                }
            }
        }

        private void OnCutReleased(ulong host, MultiplayerSaveMessageCodec.Frame cut)
        {
            if (!frozen || cut.RoundId != frozenRound || frozenSession == null ||
                frozenSession.HostSteamId != host || !frozenSession.Equals(cut.Session))
            {
                // Not this member's round (or none): nothing to thaw and nothing to learn.
                port.Log("[MultiplayerSave] ignored a thaw for a round this peer is not frozen in");
                return;
            }
            Thaw("the host released the round (" + cut.CutOutcome + ")");
        }

        private void OnResult(ulong host, MultiplayerSaveMessageCodec.Frame frame)
        {
            Request open = request;
            if (open == null || frame.RequestId != open.Id || frame.Result == null ||
                !port.TryReadSession(out MultiplayerSaveSession session, out _) || session == null ||
                !session.Equals(frame.Session) || session.HostSteamId != host)
            {
                port.Log("[MultiplayerSave] ignored an answer to a save request this peer has not open");
                return;
            }
            MultiplayerSaveResult result = frame.Result;
            if (result.Status == MultiplayerSaveResultStatus.Started)
            {
                // The host answered: the shorter first-answer wait is over, the longer wait for the result stays.
                open.Started = true;
                return;
            }

            string line = MultiplayerSaveWording.ForRequester(result, port.NameOf);
            MultiplayerSaveClientOutcome outcome;
            switch (result.Status)
            {
                case MultiplayerSaveResultStatus.Accepted:
                    outcome = MultiplayerSaveClientOutcome.Saved;
                    break;
                case MultiplayerSaveResultStatus.Busy:
                    outcome = MultiplayerSaveClientOutcome.Busy;
                    break;
                case MultiplayerSaveResultStatus.Rejected:
                    outcome = MultiplayerSaveClientOutcome.Rejected;
                    break;
                default:
                    outcome = MultiplayerSaveClientOutcome.Cancelled;
                    break;
            }
            EndRequest(outcome, line);
        }

        // ------------------------------------------------------------------------
        // This member's own save action

        /// <summary>
        /// This member asks the host for a save. <paramref name="completed"/> is called exactly once with
        /// how it ended (and the chat has said so in one line), from this call when it could not be sent
        /// and otherwise from a later answer, pump or the end of the session. False, and nothing called,
        /// when the lane is not available to this peer now (no accepted member session).
        /// </summary>
        internal bool TryRequestSave(Action<MultiplayerSaveClientOutcome> completed)
        {
            if (completed == null) throw new ArgumentNullException(nameof(completed));
            if (!port.TryReadSession(out MultiplayerSaveSession session, out _) || session == null)
                return false;
            if (request != null)
            {
                port.Chat("Save not started: you already asked the host for a save.");
                completed(MultiplayerSaveClientOutcome.Busy);
                return true;
            }
            Guid id = requestIds();
            if (!MultiplayerSaveMessageCodec.Frame.TryCreateSaveRequest(session, id,
                    out MultiplayerSaveMessageCodec.Frame frame) ||
                !MultiplayerSaveMessageCodec.TryEncode(frame, out byte[] bytes))
            {
                port.Chat("Save not started: the host could not be reached.");
                completed(MultiplayerSaveClientOutcome.NotSent);
                return true;
            }

            // Register the request before the bytes leave: a transport or native callback
            // can answer or end the session synchronously inside the send. Without this,
            // that answer is dropped and the later assignment resurrects a request for an
            // ended session.
            var pending = new Request(id, session, nowMilliseconds(), completed);
            request = pending;
            if (!port.TrySendToHost(bytes, () => IsCurrent(session)))
            {
                // A synchronous callback may already have ended this exact request;
                // only the still-open one is failed here, and only once.
                if (ReferenceEquals(request, pending))
                {
                    request = null;
                    port.Chat("Save not started: the host could not be reached.");
                    pending.Completed(MultiplayerSaveClientOutcome.NotSent);
                }
                return true;
            }

            // A silent session replacement during the send must not leave a stuck request.
            if (ReferenceEquals(request, pending) && !IsCurrent(pending.Session))
                EndRequest(MultiplayerSaveClientOutcome.SessionEnded, null);
            return true;
        }

        // ------------------------------------------------------------------------
        // The pump, the watchdog and the end of a session

        /// <summary>
        /// Once a frame: a session that is gone or replaced thaws this member, the watchdog thaws it when
        /// the cut-released frame never came, and a request nobody answered is given up.
        /// </summary>
        internal void Pump()
        {
            long now = nowMilliseconds();
            if (frozen)
            {
                if (!IsCurrent(frozenSession))
                    Thaw("the session ended or changed");
                else if (Elapsed(now, frozenAtMilliseconds) >= WatchdogMilliseconds)
                {
                    port.Log("[MultiplayerSave] the host never released the round: the watchdog thawed this peer");
                    Thaw("the watchdog");
                }
            }
            Request open = request;
            if (open == null) return;
            if (!IsCurrent(open.Session))
                EndRequest(MultiplayerSaveClientOutcome.SessionEnded, null);
            else if (Elapsed(now, open.SentAtMilliseconds) >= (open.Started
                         ? RequestExpiryMilliseconds : FirstAnswerMilliseconds))
                EndRequest(MultiplayerSaveClientOutcome.GaveUp,
                    "The save was cancelled: the host did not answer in time.");
        }

        /// <summary>The host left the lobby: nothing it asked is going to be released.</summary>
        internal void OnPeerLeft(ulong steamId)
        {
            if (steamId == 0UL) return;
            if (frozen && frozenSession != null && frozenSession.HostSteamId == steamId)
                Thaw("the host left");
            if (request != null && request.Session.HostSteamId == steamId)
                EndRequest(MultiplayerSaveClientOutcome.SessionEnded, null);
        }

        /// <summary>
        /// The session ended or was replaced: this member is thawed, a request that waits is ended with
        /// no line (there is nobody to read it), and everything remembered goes.
        /// </summary>
        internal void EndSession()
        {
            if (frozen) Thaw("the session ended");
            if (request != null) EndRequest(MultiplayerSaveClientOutcome.SessionEnded, null);
            endedRounds.Clear();
        }

        // ------------------------------------------------------------------------

        private void Thaw(string why)
        {
            if (!frozen) return;
            frozen = false;
            thaws++;
            endedRounds.Enqueue(frozenRound);
            while (endedRounds.Count > RememberedRounds) endedRounds.Dequeue();
            port.Log("[MultiplayerSave] thawed: " + why);
            SafeRelease();
            frozenSession = null;
        }

        private void SafeRelease()
        {
            try { freeze.Release(); }
            catch (Exception ex)
            {
                port.Log("[MultiplayerSave] the thaw failed: " + ex.GetType().Name);
            }
        }

        private void EndRequest(MultiplayerSaveClientOutcome outcome, string line)
        {
            Request open = request;
            request = null;
            if (open == null) return;
            try
            {
                if (!string.IsNullOrEmpty(line)) port.Chat(line);
            }
            catch (Exception ex)
            {
                port.Log("[MultiplayerSave] the chat line failed: " + ex.GetType().Name);
            }
            try { open.Completed(outcome); }
            catch (Exception ex)
            {
                port.Log("[MultiplayerSave] the save feedback failed: " + ex.GetType().Name);
            }
        }

        private bool IsCurrent(MultiplayerSaveSession session)
            => session != null && port.TryReadSession(out MultiplayerSaveSession now, out _) &&
               now != null && session.Equals(now);

        private static long Elapsed(long now, long then)
        {
            long elapsed = now - then;
            return elapsed < 0L ? 0L : elapsed;
        }

        // The one save this member has asked for and not yet had answered.
        private sealed class Request
        {
            internal readonly Guid Id;
            internal readonly MultiplayerSaveSession Session;
            internal readonly long SentAtMilliseconds;
            internal readonly Action<MultiplayerSaveClientOutcome> Completed;

            /// <summary>True once the host's Started arrived.</summary>
            internal bool Started;

            internal Request(Guid id, MultiplayerSaveSession session, long sentAt,
                Action<MultiplayerSaveClientOutcome> completed)
            {
                Id = id;
                Session = session;
                SentAtMilliseconds = sentAt;
                Completed = completed;
            }
        }
    }
}
