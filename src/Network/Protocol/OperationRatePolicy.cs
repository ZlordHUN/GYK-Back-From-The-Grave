using System;
using System.Globalization;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// How the receive funnel treats the operation budget of one application
    /// opcode.
    ///
    /// Direction, ownership and session admission answer "may this sender send
    /// this opcode at all". None of them answers "how often": a member that may
    /// ask a question may still ask it a thousand times a frame, and every
    /// admitted request costs the receiver a handler run, usually a reply and
    /// often a log line. The mode is the reviewed answer to whether this revision
    /// meters an opcode, and what an overrun costs the sender.
    /// </summary>
    public enum OperationRateMode
    {
        /// <summary>
        /// Not a dispatched application opcode in this revision, so no budget
        /// decision exists. Refused beside every limiter outcome, which makes it
        /// the safe value to leave in the out parameter of a failed lookup.
        /// </summary>
        None = 0,

        /// <summary>
        /// Deliberately not metered here. These are streams and host-authored
        /// frames that another mechanism already bounds (a sequence cursor, a
        /// transfer state machine, the per-frame receive budget, or a pending
        /// request the reply has to match), where a token bucket would add a way
        /// to lose legitimate traffic without removing a way to flood.
        /// </summary>
        Unmetered = 1,

        /// <summary>
        /// Metered, but an overrun is only counted and reported; the packet is
        /// still dispatched. Used for requests nothing retransmits, where a wrong
        /// number would silently lose a legitimate action, until live rates have
        /// been measured.
        /// </summary>
        Observe = 2,

        /// <summary>
        /// Metered, and an overrun is dropped before any handler parses it. Used
        /// only for requests whose sender repeats them on its own, so a dropped
        /// legitimate request is recovered by the next attempt.
        /// </summary>
        Enforce = 3
    }

    /// <summary>
    /// The outcome of charging one packet against a budget. The refused value is
    /// zero, so an uninitialised decision can never read as permission.
    /// </summary>
    public enum OperationRateDecision
    {
        /// <summary>No token was available, or the request could not be judged.</summary>
        Limited = 0,

        /// <summary>The packet is inside its budget, or the opcode is unmetered.</summary>
        Allowed = 1,

        /// <summary>
        /// The sender has no bucket for this metered opcode and the table had no
        /// room for one: every bucket held was still in debt. The sender exceeded
        /// nothing; its budget could not be checked. Counted and reported apart
        /// from an overrun.
        /// </summary>
        NoRoom = 2
    }

    /// <summary>
    /// The declared operation budget of one opcode: how many packets one sender
    /// may send back to back, and how quickly that allowance returns.
    ///
    /// Values are only created through the three named factories, so an unmetered
    /// budget cannot carry numbers that look like a limit and a metered one cannot
    /// be mistaken for unmetered. The default value has mode <c>None</c> and is
    /// refused everywhere.
    /// </summary>
    public readonly struct OperationRateBudget
    {
        private OperationRateBudget(OperationRateMode mode, int burst, double refillPerSecond)
        {
            Mode = mode;
            Burst = burst;
            RefillPerSecond = refillPerSecond;
        }

        public OperationRateMode Mode { get; }

        /// <summary>Packets one sender may send back to back; zero when unmetered.</summary>
        public int Burst { get; }

        /// <summary>Tokens returned per second of real time; zero when unmetered.</summary>
        public double RefillPerSecond { get; }

        /// <summary>The budget of an opcode this table deliberately does not meter.</summary>
        public static OperationRateBudget Unmetered =>
            new OperationRateBudget(OperationRateMode.Unmetered, 0, 0d);

        /// <summary>A metered budget whose overrun is reported but still dispatched.</summary>
        public static OperationRateBudget Observe(int burst, double refillPerSecond)
        {
            return new OperationRateBudget(OperationRateMode.Observe, burst, refillPerSecond);
        }

        /// <summary>A metered budget whose overrun is dropped before dispatch.</summary>
        public static OperationRateBudget Enforce(int burst, double refillPerSecond)
        {
            return new OperationRateBudget(OperationRateMode.Enforce, burst, refillPerSecond);
        }

        /// <summary>True when a token bucket is charged for this budget.</summary>
        public bool IsMetered =>
            Mode == OperationRateMode.Observe || Mode == OperationRateMode.Enforce;

        /// <summary>
        /// True when the budget is one the limiter can act on. The factories do
        /// not throw, because a throw on the receive path would turn a table typo
        /// into a dropped frame drain; an out-of-range budget is refused by the
        /// limiter instead and fails the table test. The comparisons are written
        /// so a not-a-number refill is invalid.
        /// </summary>
        public bool IsValid
        {
            get
            {
                switch (Mode)
                {
                    case OperationRateMode.Unmetered:
                        return Burst == 0 && RefillPerSecond == 0d;
                    case OperationRateMode.Observe:
                    case OperationRateMode.Enforce:
                        return Burst >= 1 && Burst <= OperationRatePolicy.MaxBurst &&
                            RefillPerSecond > 0d &&
                            RefillPerSecond <= OperationRatePolicy.MaxRefillPerSecond;
                    default:
                        return false;
                }
            }
        }
    }

    /// <summary>
    /// The operation budget of every dispatched opcode.
    ///
    /// Like the direction, ownership and session tables, this is one reviewed
    /// switch: a value this revision dispatches has exactly one budget decision,
    /// and a value it does not dispatch has none. The metered set is deliberately
    /// small. It holds request opcodes: a packet whose only purpose is to make
    /// the receiver do work or answer, sent by a role that the other tables
    /// already allow to send it.
    ///
    /// <list type="bullet">
    /// <item><c>Enforce</c> is limited to requests whose sender repeats them on
    /// its own (a retry timer, a probe loop, or a person pressing the button
    /// again), so a dropped legitimate request is recovered without help.</item>
    /// <item><c>Observe</c> holds requests nothing retransmits. Dropping one would
    /// lose a chat line, a trade step or an interaction with no recovery, so an
    /// overrun is only counted and reported until live rates are measured.</item>
    /// <item>Everything else is <c>Unmetered</c> on purpose, not by omission; the
    /// groups below say what bounds each of them instead.</item>
    /// </list>
    ///
    /// The burst and refill numbers are provisional. They were chosen from the
    /// sender cadence visible in source, with headroom, and have not been measured
    /// against live sessions; changing one is a policy decision that the pinned
    /// test list makes visible.
    ///
    /// The legacy string save lane is not an opcode and is not judged here: its
    /// request frame has its own retry budget and its own lane policy.
    /// </summary>
    public static class OperationRatePolicy
    {
        /// <summary>
        /// Largest burst a metered budget may declare. A larger allowance is no
        /// longer a limit, and has to be declared unmetered on purpose.
        /// </summary>
        public const int MaxBurst = 64;

        /// <summary>Largest refill a metered budget may declare, for the same reason.</summary>
        public const double MaxRefillPerSecond = 32d;

        /// <summary>
        /// The declared budget of one opcode. False only for values this revision
        /// does not dispatch; the out parameter is then the refused default.
        /// </summary>
        public static bool TryGetBudget(Op op, out OperationRateBudget budget)
        {
            switch (op)
            {
                // ---- Enforced: requests their sender repeats on its own -------
                case Op.LobbyRequest:
                    // One per join attempt through Steam Rich Presence; a person
                    // repeats the join. The reply names the host's lobby.
                    budget = OperationRateBudget.Enforce(4, 0.5d);
                    return true;
                case Op.Invite:
                    // One per invitation a person sends; each one raises a
                    // notification on the receiver.
                    budget = OperationRateBudget.Enforce(4, 0.5d);
                    return true;
                case Op.Ping:
                    // A latency probe every few seconds per peer plus the
                    // browser's paced attempts; every one is answered with a Pong.
                    budget = OperationRateBudget.Enforce(8, 2d);
                    return true;
                case Op.PeerHealthProbe:
                    // A native-route member's probe loop (one every two seconds)
                    // and its answers to ours (one per probe we send) share the
                    // opcode: about one frame a second from a healthy peer. After
                    // a hitch it answers up to sixteen queued probes at once, so
                    // the burst covers them. Every fresh probe is answered, so a
                    // flood would be reflected.
                    budget = OperationRateBudget.Enforce(18, 2d);
                    return true;
                case Op.HostSaveListRequest:
                    // Repeated every two seconds only while the first list is
                    // missing; every one makes the host enumerate its save slots.
                    budget = OperationRateBudget.Enforce(4, 1d);
                    return true;
                case Op.CosmeticsRequest:
                    // Repeated every second per missing peer while loading, and
                    // sent once more when a remote player is spawned; every one
                    // is answered with a full cosmetics frame.
                    budget = OperationRateBudget.Enforce(8, 2d);
                    return true;
                case Op.StoryItemRecord:
                    // A member's report of a quest item the story took or gave, and
                    // the host's whole record in answer. A quest changes hands a few
                    // times a minute at the very most, so sixteen frames back to back
                    // and two a second after that cover a cutscene that hands over
                    // several items. Both directions repeat on their own: a member
                    // resends an unanswered report on a timer and the host resends
                    // its record on a timer, so a frame dropped over budget is
                    // recovered by the next attempt.
                    budget = OperationRateBudget.Enforce(16, 2d);
                    return true;

                // ---- Observed: host-command transport (decision W, Q4) -------
                // The budget counts requests and results first and drops nothing,
                // so a measured run can set its enforced limit. The dispatcher's
                // own per-actor limiter remains the only enforced budget.
                case Op.HostCommandRequest:
                case Op.HostCommandResult:
                    budget = OperationRateBudget.Observe(16, 2d);
                    return true;

                // ---- Observed: requests nothing retransmits -------------------
                case Op.ChatMessage:
                    budget = OperationRateBudget.Observe(10, 2d);
                    return true;
                // A client's log batches. Nothing resends one, so an overrun is only
                // counted. The client sends at most four a second (one every quarter
                // second after an error); the burst absorbs the batches that bunch up
                // while the host's own frame stalls (a load or a save). The host's
                // per-sender cap bounds what one member can make it write.
                case Op.ClientLogRelay:
                    budget = OperationRateBudget.Observe(64, 4d);
                    return true;
                case Op.RunningGameJoinRequest:
                    budget = OperationRateBudget.Observe(4, 0.5d);
                    return true;
                case Op.DebugGiveRequest:
                case Op.DebugKillRequest:
                case Op.DebugKillOutcome:
                case Op.DungeonEntry:
                    budget = OperationRateBudget.Observe(8, 2d);
                    return true;
                case Op.DialogueChoice:
                    budget = OperationRateBudget.Observe(8, 4d);
                    return true;
                case Op.InteractionRequest:
                case Op.PlayerTrade:
                    budget = OperationRateBudget.Observe(32, 16d);
                    return true;
                case Op.CombatSync:
                    // Every peer authors this lane: health, durability and
                    // progress batches (each flushed at most every tenth of a
                    // second, so three frames per tenth in a sustained fight),
                    // hit reactions, death claims, drop create, collect and
                    // position frames (up to sixteen positions every fifth of
                    // a second while a pile of drops moves) and the claim
                    // round. Nothing retransmits any of them, so discarding one
                    // would lose a world item or a death presentation for good:
                    // the row observes until live rates are measured. The
                    // numbers are the table's ceiling, so an overrun is a
                    // clear anomaly.
                    budget = OperationRateBudget.Observe(64, 32d);
                    return true;
                case Op.WGODestroy:
                    // A sender announces at most six destructions a second
                    // (its burst queue), and the host relays each member's to
                    // the others, so a member hears up to its host's six plus
                    // the other members' six each. Nothing retransmits one.
                    budget = OperationRateBudget.Observe(32, 24d);
                    return true;
                case Op.SpawnSync:
                    // Members' placement, replacement, interaction-event,
                    // cutscene-actor and puff requests, the host's canonical
                    // frames and spawn notices, and the building-preview stream:
                    // a builder's cursor pose goes out about every twelfth of a
                    // second and the host relays it to the others, so up to
                    // three builders at once is about 37 frames a second from
                    // the host. Nothing retransmits a dropped one, so the row
                    // observes at the table's ceiling until live rates are
                    // measured.
                    budget = OperationRateBudget.Observe(64, 32d);
                    return true;
                case Op.WeatherSync:
                    // Host to client only. The host sends a snapshot every two
                    // seconds, so a receiver sees well under one frame a second;
                    // the burst covers a snapshot sent on top of a baseline
                    // refresh. Observed: counted, never dropped, until live
                    // rates are measured (S13g).
                    budget = OperationRateBudget.Observe(8, 2d);
                    return true;
                case Op.WorkerSync:
                    // Host to client only: a registry snapshot every ten seconds
                    // and a retry each second while one is refused (S13g).
                    budget = OperationRateBudget.Observe(8, 2d);
                    return true;
                case Op.DLCSync:
                    // Host to client only: one snapshot per sub-type (refugee camp
                    // and tavern engine) every ten seconds, plus baseline
                    // refreshes (S13g).
                    budget = OperationRateBudget.Observe(8, 2d);
                    return true;
                case Op.WGOStateSync:
                    // Host to client only. One envelope per snapshot, or a begin,
                    // up to a thousand 32 KiB chunks and an end for a large one;
                    // the reliable scheduler paces the chunks, so the row observes
                    // at the table's ceiling until live rates are measured (S13g).
                    budget = OperationRateBudget.Observe(64, 32d);
                    return true;
                case Op.TechSync:
                    // The host's snapshot (at most one a second while the state
                    // keeps changing, otherwise every five seconds) and the text
                    // events any peer's native code raises. One unlock script can
                    // raise a dozen craft events, a popup and its acknowledgement
                    // in a frame, so the burst covers one such script. Nothing
                    // retransmits a dropped event.
                    budget = OperationRateBudget.Observe(64, 8d);
                    return true;
                case Op.SleepSync:
                    // Members send their sleep and ready flags to the host (a frame
                    // only when one changes), the host broadcasts a snapshot when
                    // the party state changes and repeats it every two seconds
                    // while anyone sleeps, plus one wake notice and a completion
                    // frame per member each cycle (S13i). Observed until live rates
                    // are measured.
                    budget = OperationRateBudget.Observe(16, 4d);
                    return true;
                case Op.PlayerIdentificationColor:
                    // A member's claim (once, then a retry every 1.5 seconds up to
                    // eight times until the host's assignment arrives), the host's
                    // claim request and its assignment broadcast on a change (S13i).
                    budget = OperationRateBudget.Observe(8, 2d);
                    return true;
                case Op.InteractionZeroHp:
                    // Member to host only: one terminal per skull a player finishes.
                    // The host's own window admits eight a second per player and
                    // is charged first; the row counts what reaches the funnel
                    // (S13i).
                    budget = OperationRateBudget.Observe(16, 8d);
                    return true;
                case Op.ZoneNavSync:
                    // The host's snapshot (every few seconds while the state
                    // changes) and the navigation events any peer raises: zone
                    // discoveries, point states, zone toggles and teleport locks.
                    // A map section loading can raise many at once and nothing
                    // retransmits one, so the row observes at the table's ceiling
                    // burst with a refill above the event outbox's cadence (S13i).
                    budget = OperationRateBudget.Observe(64, 16d);
                    return true;
                case Op.QuestSync:
                    // The host's snapshot and the task, met-NPC, removal, start and
                    // end events any peer raises: a story script can raise a
                    // dozen in one frame. Nothing retransmits an event (S13i).
                    budget = OperationRateBudget.Observe(32, 8d);
                    return true;
                case Op.IntroSkipState:
                    // One intro, so the lane is quiet: a member's request or cancel
                    // to the host (the request is repeated every 0.5 s until the
                    // host's grant arrives), the host's grant and release, and the
                    // holder's hold progress, one unreliable frame every 0.1 s
                    // while the skip button is held, which every peer receives.
                    // The progress stream is the busiest part, so the numbers
                    // cover it with headroom. Observed: a counted overrun is
                    // still dispatched, because dropping a grant or a release
                    // would strand the intro (S13j fix).
                    budget = OperationRateBudget.Observe(32, 16d);
                    return true;
                case Op.SkipIntro:
                    // One empty notice, broadcast to everyone by the player who
                    // skipped its intro (a flag stops a second one in the same
                    // intro), so a second frame from one sender is already an
                    // anomaly (S13j fix).
                    budget = OperationRateBudget.Observe(4, 1d);
                    return true;
                case Op.NpcInteraction:
                    // A player's start of an interaction with an NPC, to everyone,
                    // plus a client's donkey request to the host and the host's
                    // approval naming the client. A person starts one every few
                    // seconds at the very most, but each frame that passes the owner
                    // rule costs an actor capture and a target resolution, so the
                    // row counts a flood first. Nothing retransmits one (S13j fix).
                    budget = OperationRateBudget.Observe(8, 2d);
                    return true;
                case Op.NpcInteractionComplete:
                    // The matching end of a player's NPC interaction, to everyone:
                    // one per interaction, so the cadence follows NpcInteraction.
                    // Nothing retransmits one (S13j fix).
                    budget = OperationRateBudget.Observe(8, 2d);
                    return true;
                case Op.FishingSync:
                    // The host's catch report and discovery snapshot and a member's
                    // report of a species it newly landed: one of each per new
                    // species, plus the host's snapshot every ten seconds while
                    // the lists change. A catch takes the better part of a minute.
                    // A member whose report was lost says it again, at most four
                    // for each snapshot and six a minute (FishReportHealing).
                    budget = OperationRateBudget.Observe(8, 2d);
                    return true;
                case Op.WGOTransformSync:
                    // Only the host sends it, at most one batch every 0.08 s while
                    // shared objects move (12.5 a second); a member never sends
                    // one, so any frame from a member is an anomaly the count
                    // shows. The stream is superseded by sequence, and a lossy
                    // path can deliver a backlog at once.
                    budget = OperationRateBudget.Observe(32, 24d);
                    return true;

                // ---- Unmetered: admission, replies and host-authored control --
                // Hello is consumed by the ingress before dispatch. Pong and
                // LobbyInfo are replies matched against a pending request. The
                // rest are authored by the host, whose word is already the
                // canonical one for a member (the post-save profile notice
                // among them).
                case Op.Hello:
                case Op.Pong:
                case Op.LobbyInfo:
                case Op.LobbyKick:
                case Op.GameStart:
                case Op.RunningGameJoinResponse:
                case Op.WorldParticipantRoster:
                case Op.HostSaveList:
                case Op.HostSaveSelected:
                case Op.DebugGiveGrant:
                case Op.DebugGiveResult:
                case Op.DebugKillGrant:
                case Op.DebugKillResult:
                case Op.JoinerProfileCommit:
                    budget = OperationRateBudget.Unmetered;
                    return true;

                // ---- Unmetered: the envelope wrapper ---------------------------
                // The funnel judges the opcode inside the envelope after strict
                // admission, so the wrapper itself carries no budget.
                case Op.WorldGenerationEnvelope:
                    budget = OperationRateBudget.Unmetered;
                    return true;

                // ---- Unmetered: world-entry and session lifecycle --------------
                // Each is bound to one attempt, nonce or barrier phase by its own
                // state machine, and a duplicate is refused there.
                case Op.RunningGameJoinCancel:
                case Op.ReadyToPlay:
                case Op.WorldEntryBarrier:
                case Op.GameLoaded:
                case Op.Heartbeat:
                    budget = OperationRateBudget.Unmetered;
                    return true;

                // ---- Unmetered: per-owner streams ------------------------------
                // Continuous by design and superseded by sequence; the per-frame
                // receive budget is what bounds a flood of them.
                case Op.PlayerPosition:
                case Op.PlayerState:
                case Op.PlayerAnimation:
                case Op.PlayerParity:
                case Op.PlayerVisualSync:
                case Op.PlayerParamSync:
                case Op.PlayerCosmetics:
                case Op.WorkIndicatorSync:
                case Op.FishingPresentation:
                case Op.GuestPresentation:
                    budget = OperationRateBudget.Unmetered;
                    return true;

                // ---- Unmetered: gameplay lanes ---------------------------------
                // Requests and canonical state share most of these opcodes, so
                // one number cannot fit both directions, and the member-authored
                // relays among them carry gameplay nothing retransmits. Their
                // rates are a per-lane decision that needs measurement first.
                case Op.TimeSync:
                case Op.InventorySync:
                case Op.CraftSync:
                case Op.DialogueStart:
                case Op.DialogueAdvance:
                case Op.DialogueEnd:
                case Op.DialogueBubble:
                case Op.DialogueOptions:
                case Op.DialogueHover:
                case Op.CutsceneSync:
                case Op.CutsceneWalkTo:
                case Op.CutsceneComplete:
                case Op.CutsceneCamera:
                case Op.DungeonSync:
                case Op.NpcVisualSync:
                case Op.ManualSaveActivity:
                case Op.StateBaseline:
                case Op.CampaignBodyCapacityIntent:
                    budget = OperationRateBudget.Unmetered;
                    return true;

                // ---- Unmetered: bulk transfer ----------------------------------
                // The transfer state machine binds the peer, transfer, selected
                // checkpoint and receive-boundary byte limits.
                case Op.SaveRequest:
                case Op.SaveStart:
                case Op.SaveChunk:
                case Op.SaveEnd:
                case Op.SaveAck:
                case Op.CheckpointTransfer:
                    budget = OperationRateBudget.Unmetered;
                    return true;

                // ---- Unmetered: native bootstrap enrollment --------------------
                // The coordinator admits at most one prepare/profile/publication
                // exchange per entrant of one exact frozen new-game attempt.
                case Op.NativeBootstrapEnrollment:
                    budget = OperationRateBudget.Unmetered;
                    return true;

                // ---- Unmetered: multiplayer save lane --------------------------
                // One opcode carries 64 KiB upload chunks beside once-a-round asks
                // and once-in-a-while requests, so one bucket cannot fit it. Each
                // inner kind has its own per-sender frame budget in
                // MultiplayerSaveLanePolicy, charged before the frame is decoded.
                case Op.MultiplayerSave:
                    budget = OperationRateBudget.Unmetered;
                    return true;

                // ---- Observed: platform achievement relay (one frame per host unlock, one per chunk at admission) --
                case Op.AchievementRelay:
                    budget = OperationRateBudget.Observe(16, 2d);
                    return true;

                // ---- Observed: scene teleport (one frame per teleport of a running scene) --
                case Op.SceneTeleport:
                    budget = OperationRateBudget.Observe(8, 2d);
                    return true;

                // ---- Observed: scene facing (one frame per scripted turn of the runner's player) --
                // A scene can turn its player a few times in a row (tavern_skull turns it on almost
                // every line), so the burst is wider than the teleport's.
                case Op.SceneFacing:
                    budget = OperationRateBudget.Observe(16, 4d);
                    return true;

                // ---- Unmetered: presentation commands --------------------------
                // The initiator caps its own rate as a courtesy. The receiver
                // does not rely on it: the shadow receiver bounds every sender's
                // frames a second and openings a minute itself, and drops and
                // counts the excess.
                case Op.PresentationCommand:
                    budget = OperationRateBudget.Unmetered;
                    return true;

                // Undefined values, the reserved framing bytes and the retired
                // chat-history opcode are not dispatched at all, so they have no
                // budget. The default budget is refused by the limiter and by
                // IsDispatchAllowed, so a caller that only read the out parameter
                // still cannot admit one.
                default:
                    budget = default(OperationRateBudget);
                    return false;
            }
        }

        /// <summary>
        /// True when a packet may go on to its handler. Only an enforced budget
        /// turns an overrun or a refusal for room into a drop; an observed one is
        /// dispatched either way. A mode this table does not produce is refused,
        /// so a future mode has to be classified here on purpose.
        /// </summary>
        public static bool IsDispatchAllowed(
            OperationRateMode mode,
            OperationRateDecision decision)
        {
            switch (mode)
            {
                case OperationRateMode.Unmetered:
                case OperationRateMode.Observe:
                    return true;
                case OperationRateMode.Enforce:
                    return decision == OperationRateDecision.Allowed;
                default:
                    return false;
            }
        }

        /// <summary>
        /// True when the outcome is an overrun, worth a counter and a throttled
        /// log line: a metered opcode that found no token, whether or not it was
        /// dropped. A refusal for room is not an overrun; see
        /// <see cref="IsRoomRefusal"/>.
        /// </summary>
        public static bool IsOverBudget(
            OperationRateMode mode,
            OperationRateDecision decision)
        {
            if (decision != OperationRateDecision.Limited)
                return false;
            return mode == OperationRateMode.Observe || mode == OperationRateMode.Enforce;
        }

        /// <summary>
        /// True when a metered packet was refused room in a full table. Its
        /// sender exceeded nothing, so it is counted and worded apart from an
        /// overrun.
        /// </summary>
        public static bool IsRoomRefusal(
            OperationRateMode mode,
            OperationRateDecision decision)
        {
            if (decision != OperationRateDecision.NoRoom)
                return false;
            return mode == OperationRateMode.Observe || mode == OperationRateMode.Enforce;
        }

        /// <summary>
        /// The line the funnel reports for one charged packet, or null when there
        /// is nothing to report: an overrun names the budget it exceeded, a
        /// refusal for room says the budget was not checked, and a packet inside
        /// its budget or of an unmetered opcode reports nothing. An undispatched
        /// value reports nothing here either: the direction table refuses it
        /// first, and its refusal is logged there.
        /// </summary>
        public static string DescribeOutcome(
            Op op,
            OperationRateBudget budget,
            OperationRateDecision decision)
        {
            if (IsOverBudget(budget.Mode, decision))
                return DescribeLimited(op, budget);
            if (IsRoomRefusal(budget.Mode, decision))
                return DescribeNoRoom(op, budget);
            return null;
        }

        /// <summary>
        /// One log line for a packet refused room in a full table: its sender
        /// holds no bucket for the opcode and every bucket held is still in debt,
        /// so the budget was not checked and the sender exceeded nothing.
        /// </summary>
        public static string DescribeNoRoom(Op op, OperationRateBudget budget)
        {
            switch (budget.Mode)
            {
                case OperationRateMode.Enforce:
                    return $"{op} found no room in a full operation-rate table, so its enforced " +
                        "budget was not checked; dropped before dispatch";
                case OperationRateMode.Observe:
                    return $"{op} found no room in a full operation-rate table, so its observed " +
                        "budget was not checked; still dispatched";
                case OperationRateMode.Unmetered:
                    return $"{op} is unmetered and needs no room in the operation-rate table";
                default:
                    return $"{op} has no declared operation budget and is not dispatched";
            }
        }

        /// <summary>
        /// One log line naming the opcode, its mode and budget and what happened
        /// to the packet, so an overrun is diagnosable without a packet capture.
        /// Numbers are written culture-invariantly so the line reads the same on
        /// every machine.
        /// </summary>
        public static string DescribeLimited(Op op, OperationRateBudget budget)
        {
            string mode;
            string consequence;
            switch (budget.Mode)
            {
                case OperationRateMode.Enforce:
                    mode = "enforced";
                    consequence = "dropped before dispatch";
                    break;
                case OperationRateMode.Observe:
                    mode = "observed";
                    consequence = "still dispatched";
                    break;
                case OperationRateMode.Unmetered:
                    return $"{op} is unmetered and has no operation budget to exceed";
                default:
                    return $"{op} has no declared operation budget and is not dispatched";
            }

            return $"{op} exceeded its {mode} operation budget " +
                $"(burst={budget.Burst.ToString(CultureInfo.InvariantCulture)}, " +
                $"refill={budget.RefillPerSecond.ToString("0.###", CultureInfo.InvariantCulture)}/s); " +
                consequence;
        }

        /// <summary>
        /// One line counting the table by mode, for a startup log and for the test
        /// that pins the counts.
        /// </summary>
        public static string DescribeCoverage()
        {
            int classified = 0;
            int unmetered = 0;
            int observed = 0;
            int enforced = 0;
            foreach (Op op in Enum.GetValues(typeof(Op)))
            {
                if (!TryGetBudget(op, out OperationRateBudget budget))
                    continue;
                classified++;
                switch (budget.Mode)
                {
                    case OperationRateMode.Unmetered: unmetered++; break;
                    case OperationRateMode.Observe: observed++; break;
                    case OperationRateMode.Enforce: enforced++; break;
                }
            }

            return "opcodes=" + classified.ToString(CultureInfo.InvariantCulture) +
                " unmetered=" + unmetered.ToString(CultureInfo.InvariantCulture) +
                " observe=" + observed.ToString(CultureInfo.InvariantCulture) +
                " enforce=" + enforced.ToString(CultureInfo.InvariantCulture);
        }
    }
}
