using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    // The host-side record round of a checkpoint of more than the host (Phase A slice NP1).
    // The coordinator's Request is synchronous on the main thread and Steam is pumped
    // between frames, so the host cannot wait for a client's record inside it. A round
    // therefore runs first, over several frames, and hands the coordinator the bodies it
    // collected; the coordinator's own machine is unchanged. Nothing here names a Unity,
    // Steam or wire type: the transport and the freeze are injected, and there is no
    // production implementation of either yet.

    // --------------------------------------------------------------------------
    // Values

    /// <summary>
    /// How long a round waits for the members it asked, in milliseconds of the injected
    /// clock. A round that is still missing a body when the time is up fails and names who.
    /// </summary>
    internal sealed class HostCheckpointRoundPolicy
    {
        /// <summary>About the wake barrier's 15 seconds.</summary>
        internal const long DefaultDeadlineMilliseconds = 15000L;

        internal const long MaximumDeadlineMilliseconds = 5L * 60L * 1000L;

        private HostCheckpointRoundPolicy(long deadlineMilliseconds)
        {
            DeadlineMilliseconds = deadlineMilliseconds;
        }

        internal static HostCheckpointRoundPolicy Default { get; } =
            new HostCheckpointRoundPolicy(DefaultDeadlineMilliseconds);

        internal long DeadlineMilliseconds { get; }

        internal static bool TryCreate(long deadlineMilliseconds, out HostCheckpointRoundPolicy policy)
        {
            policy = null;
            if (deadlineMilliseconds < 1L || deadlineMilliseconds > MaximumDeadlineMilliseconds)
                return false;
            policy = new HostCheckpointRoundPolicy(deadlineMilliseconds);
            return true;
        }
    }

    /// <summary>
    /// What the host tells one client when a round asks for its character: the round, the
    /// session, the exact parent head, the client and the revision its record will have.
    /// The client answers with the same binding. It carries no payload.
    /// </summary>
    internal sealed class HostCheckpointRecordAsk
    {
        private HostCheckpointRecordAsk(Guid roundId, Guid sessionId,
            CampaignRevisionReference parentHead, ulong actorSteamId, ulong expectedRevision)
        {
            RoundId = roundId;
            SessionId = sessionId;
            ParentHead = parentHead;
            ActorSteamId = actorSteamId;
            ExpectedRevision = expectedRevision;
        }

        internal Guid RoundId { get; }
        internal Guid SessionId { get; }
        internal CampaignRevisionReference ParentHead { get; }

        /// <summary>The client being asked; the body must be that client's own character.</summary>
        internal ulong ActorSteamId { get; }

        /// <summary>The parent's revision of the client's record plus one.</summary>
        internal ulong ExpectedRevision { get; }

        internal static bool TryCreate(Guid roundId, Guid sessionId,
            CampaignRevisionReference parentHead, ulong actorSteamId, ulong expectedRevision,
            out HostCheckpointRecordAsk ask)
        {
            ask = null;
            if (roundId == Guid.Empty || sessionId == Guid.Empty || parentHead == null ||
                actorSteamId == 0UL || expectedRevision < 2UL) return false;
            ask = new HostCheckpointRecordAsk(roundId, sessionId, parentHead, actorSteamId,
                expectedRevision);
            return true;
        }
    }

    /// <summary>
    /// One client's answer to an ask: its canonical character body and the binding it was
    /// asked under. The transport that decoded it fills in the authenticated sender; the
    /// round checks every field again and trusts none of them. A body is content only: the
    /// host frames it, and the typed admission judges it.
    /// </summary>
    internal sealed class HostCheckpointUploadedBody
    {
        private readonly byte[] body;

        private HostCheckpointUploadedBody(ulong senderSteamId, Guid roundId, Guid sessionId,
            CampaignRevisionReference parentHead, ulong ownerSteamId, ulong expectedRevision,
            byte[] ownedBody)
        {
            SenderSteamId = senderSteamId;
            RoundId = roundId;
            SessionId = sessionId;
            ParentHead = parentHead;
            OwnerSteamId = ownerSteamId;
            ExpectedRevision = expectedRevision;
            body = ownedBody;
        }

        /// <summary>The authenticated player the transport received this from.</summary>
        internal ulong SenderSteamId { get; }

        internal Guid RoundId { get; }
        internal Guid SessionId { get; }
        internal CampaignRevisionReference ParentHead { get; }

        /// <summary>Whose character the body claims to be.</summary>
        internal ulong OwnerSteamId { get; }

        /// <summary>The revision the client was asked to answer for.</summary>
        internal ulong ExpectedRevision { get; }

        internal int BodyLength => body.Length;
        internal byte[] CopyBody() => (byte[])body.Clone();

        internal static bool TryCreate(ulong senderSteamId, Guid roundId, Guid sessionId,
            CampaignRevisionReference parentHead, ulong ownerSteamId, ulong expectedRevision,
            byte[] profileBody, out HostCheckpointUploadedBody upload)
        {
            upload = null;
            if (senderSteamId == 0UL || ownerSteamId == 0UL || roundId == Guid.Empty ||
                sessionId == Guid.Empty || parentHead == null || expectedRevision == 0UL ||
                profileBody == null || profileBody.Length == 0 ||
                profileBody.Length > CampaignCharacterRecordCodec.MaximumProfileBodyBytes)
                return false;
            upload = new HostCheckpointUploadedBody(senderSteamId, roundId, sessionId, parentHead,
                ownerSteamId, expectedRevision, (byte[])profileBody.Clone());
            return true;
        }
    }

    // --------------------------------------------------------------------------
    // Seams

    /// <summary>
    /// How the host asks a client for its body. There is no production implementation: the
    /// wire that will carry the ask and the upload comes later. The reply does not come back
    /// through this interface: whatever receives the client's upload on the main thread hands
    /// it to <see cref="HostCheckpointRecordRound.Offer"/>.
    /// </summary>
    internal interface IHostCheckpointRecordTransport
    {
        /// <summary>
        /// Sends one client the ask. False means it could not be sent now; the round then
        /// fails and names that client.
        /// </summary>
        bool TryAsk(HostCheckpointRecordAsk ask, out string refusal);
    }

    /// <summary>
    /// What the host does for one member after the freeze has been entered and right before it asks
    /// that member for its body (the trade lane re-sends a commit the member has not acknowledged, so the
    /// commit reaches it ahead of the ask on the same ordered stream). Optional: with none, nothing
    /// is done and the ask goes out as before.
    /// </summary>
    internal interface IHostCheckpointAskPreparation
    {
        /// <summary>
        /// Called once for the host itself, after the interval hold and before anyone is frozen, and then once
        /// per asked member, in ascending order, after the freeze entered and before
        /// <see cref="IHostCheckpointRecordTransport.TryAsk"/> for that member. False means that member
        /// cannot be asked: the round exits naming that member, with <paramref name="refusal"/> as the short
        /// plain detail (no payload) and <paramref name="block"/> as what the member is in the middle of. The
        /// cause is <see cref="HostCheckpointRoundCause.TradeOpen"/> for a trade block (open, in transit or held),
        /// <see cref="HostCheckpointRoundCause.StationInUse"/> for a station block and
        /// <see cref="HostCheckpointRoundCause.AskRefused"/> for every other kind. A refusal whose block is
        /// <see cref="SaveAskBlock.None"/> or not defined is read as <see cref="SaveAskBlock.Other"/>, and so is
        /// a call that throws. A preparation must leave nothing to undo: the round can be
        /// abandoned after a member was prepared (a later preparation or ask refused, the deadline, a
        /// cancel) and the preparation hears nothing of it. The round may already have exited, by a re-entrant
        /// cancel, when the call returns; it then exits once and nothing further is asked.
        /// </summary>
        bool TryPrepare(Guid roundId, ulong memberSteamId, out string refusal, out SaveAskBlock block);
    }

    /// <summary>
    /// Freezes the world for everyone while a multiplayer save is taken (input and game time,
    /// with the saving icon for all), and thaws it. Nothing real implements it yet.
    /// </summary>
    internal interface IHostCheckpointFreeze
    {
        /// <summary>
        /// Freezes everyone in the roster. False means nothing was frozen and the round does
        /// not open. A call that throws is treated as possibly frozen and is released.
        /// </summary>
        bool TryEnter(Guid roundId, IReadOnlyList<ulong> roster, out string refusal);

        /// <summary>
        /// Thaws everyone. The round calls it exactly once for every freeze it entered, at
        /// whichever exit the round takes, and ignores anything it throws.
        /// </summary>
        void Release(Guid roundId);
    }

    // --------------------------------------------------------------------------
    // Answers

    /// <summary>What the round did with one offered body.</summary>
    internal enum HostCheckpointOffer : byte
    {
        /// <summary>The body is the member's own for this round and is kept; it is not yet framed or admitted.</summary>
        Accepted = 1,

        /// <summary>Late: no round is collecting, it is already running the checkpoint, or its deadline passed.</summary>
        NotCollecting,

        /// <summary>No body at all.</summary>
        Malformed,

        /// <summary>Stale: it answers another round.</summary>
        WrongRound,

        /// <summary>Foreign: it is bound to another session.</summary>
        WrongSession,

        /// <summary>Stale: it is bound to a parent head that is not this round's.</summary>
        WrongHead,

        /// <summary>Foreign: the character is not one this round asked (the host's, an outsider's).</summary>
        NotAsked,

        /// <summary>Foreign: the authenticated sender is not the character's owner.</summary>
        SenderNotOwner,

        /// <summary>Stale: not exactly the parent's revision plus one.</summary>
        WrongRevision,

        /// <summary>That member already answered; the first body stays.</summary>
        Duplicate
    }

    /// <summary>Why a round failed before the coordinator ran, or failed to run it.</summary>
    internal enum HostCheckpointRoundCause : byte
    {
        None = 0,

        /// <summary>The multi-member switch is off.</summary>
        Disabled,

        /// <summary>The freeze would not enter; nobody was frozen.</summary>
        FreezeRefused,

        /// <summary>A client could not be asked.</summary>
        AskRefused,

        /// <summary>A client is not enrolled in the parent checkpoint, so it has no revision to advance.</summary>
        MemberNotEnrolled,

        /// <summary>The parent checkpoint could not be reopened to read the clients' revisions.</summary>
        ParentUnavailable,

        /// <summary>The time was up with bodies missing.</summary>
        Deadline,

        /// <summary>The authenticated active roster no longer equals the round's roster.</summary>
        CensusChanged,

        /// <summary>The accepted session, the host or the local-host fact no longer holds.</summary>
        AuthorityLost,

        /// <summary>The live campaign head is no longer the round's parent.</summary>
        HeadChanged,

        /// <summary>The round was cancelled or replaced from outside.</summary>
        Cancelled,

        /// <summary>A seam threw.</summary>
        Fault,

        /// <summary>A seam answered with something the round will not use.</summary>
        InvalidOutput,

        /// <summary>
        /// The campaign has an actor-operation interval, and no interval closer is wired, so an empty
        /// closing receipt set would strand what it holds. Found before anyone was frozen.
        /// </summary>
        IntervalPresent,

        /// <summary>
        /// The interval store could not be read (or its writer could not be held), so its absence
        /// cannot be proven. Not the same as an interval existing. Found before anyone was frozen.
        /// </summary>
        IntervalUnreadable,

        /// <summary>
        /// A player's record in the parent checkpoint carries tracked story items (artifact projections),
        /// which a live capture does not re-derive across revisions. The player is named. Found before
        /// anyone was frozen.
        /// </summary>
        ArtifactCustody,

        /// <summary>A save of this campaign was interrupted and may have committed; only a restart recovers it.</summary>
        RecoveryRequired,

        /// <summary>
        /// A trade of the named player is not settled: open, ended with its commit or cancellation still on the
        /// way, or its items still held (Phase A P2A-S2, inside the unreleased revision 66). Told as "has a trade
        /// that is not settled yet", which is true for all three; the host's own line has the kind. Found when a
        /// lane prepared the player for the ask. The host is never named on the wire, so a failure that names
        /// nobody is the host's own trade.
        /// </summary>
        TradeOpen,

        /// <summary>
        /// The named player is working at a station, or a station lease or craft settlement of theirs has
        /// only just ended, which can concern a player who is elsewhere (Phase A P2A-S2, inside the unreleased
        /// revision 66). Told as "has work at a station that is not settled yet", which is true for all of
        /// them; the host's own line has the kind. Found when a lane prepared the player for the ask. A failure
        /// that names nobody is the host's own station.
        /// </summary>
        StationInUse
    }

    /// <summary>What the interval store showed when the round looked, before it froze anyone.</summary>
    internal enum HostCheckpointIntervalEvidence : byte
    {
        /// <summary>The store was read and the campaign has no interval, no birth in progress and no anchor.</summary>
        Absent = 1,

        /// <summary>The store shows an interval, an anchor, its storage or a birth in progress.</summary>
        Present,

        /// <summary>The store could not be read. This is not evidence of an interval.</summary>
        Unreadable
    }

    /// <summary>
    /// Looks at the campaign's actor-operation interval before a round freezes anyone, and holds the
    /// interval store's writer from that look until the round has exited (the publish outcome is known),
    /// so no interval can be born between the look and the publish. The hold is taken first and read
    /// second, as newcomer enrollment does.
    /// </summary>
    internal interface IHostCheckpointIntervalGuard
    {
        /// <summary>
        /// True means the writer is held: <paramref name="hold"/> releases it and
        /// <paramref name="evidence"/> says what the store showed. False means no hold was taken
        /// (<paramref name="refusal"/> says why); it is never reported as an interval.
        /// </summary>
        bool TryHold(CampaignRevisionReference head, out IDisposable hold,
            out HostCheckpointIntervalEvidence evidence, out string refusal);
    }

    internal enum HostCheckpointRoundResultKind : byte
    {
        /// <summary>The coordinator gave the answer, from its own admission or after it ran. See <see cref="HostCheckpointRoundResult.Coordinator"/>.</summary>
        Answered = 1,

        /// <summary>The round failed on its own; the coordinator never ran.</summary>
        Failed
    }

    /// <summary>The single result of one round request.</summary>
    internal sealed class HostCheckpointRoundResult
    {
        internal const int MaximumDetailCharacters = 160;

        private readonly ulong[] missingMembers;

        private HostCheckpointRoundResult(HostCheckpointRoundResultKind kind,
            HostCheckpointRoundCause cause, HostCheckpointResult coordinator, Guid roundId,
            ulong[] missing, string detail, SaveAskBlock askBlock)
        {
            Kind = kind;
            Cause = cause;
            Coordinator = coordinator;
            RoundId = roundId;
            missingMembers = missing == null ? new ulong[0] : (ulong[])missing.Clone();
            Detail = Bound(detail);
            AskBlock = askBlock;
        }

        internal HostCheckpointRoundResultKind Kind { get; }
        internal HostCheckpointRoundCause Cause { get; }

        /// <summary>The coordinator's answer; null when the round failed on its own.</summary>
        internal HostCheckpointResult Coordinator { get; }

        /// <summary>The round that was opened; empty when the request was answered before one was.</summary>
        internal Guid RoundId { get; }

        /// <summary>Short bounded text; never payload content.</summary>
        internal string Detail { get; }

        /// <summary>
        /// What the refused member was in the middle of, when a lane refused to prepare it for the ask; else
        /// none. Host-side only: the wire carries the round cause, and the trade and station kinds have a
        /// cause of their own. The other kinds only sharpen the host's own line.
        /// </summary>
        internal SaveAskBlock AskBlock { get; }

        internal bool IsAccepted => Kind == HostCheckpointRoundResultKind.Answered &&
            Coordinator != null && Coordinator.IsAccepted;

        /// <summary>The members that had not answered when the round ended, ascending.</summary>
        internal int MissingMemberCount => missingMembers.Length;

        internal ulong[] CopyMissingMembers() => (ulong[])missingMembers.Clone();

        internal static HostCheckpointRoundResult Answered(HostCheckpointResult coordinator,
            Guid roundId)
            => new HostCheckpointRoundResult(HostCheckpointRoundResultKind.Answered,
                HostCheckpointRoundCause.None, coordinator, roundId, null, null, SaveAskBlock.None);

        internal static HostCheckpointRoundResult Failed(HostCheckpointRoundCause cause,
            Guid roundId, ulong[] missing, string detail)
            => Failed(cause, roundId, missing, detail, SaveAskBlock.None);

        internal static HostCheckpointRoundResult Failed(HostCheckpointRoundCause cause,
            Guid roundId, ulong[] missing, string detail, SaveAskBlock askBlock)
            => new HostCheckpointRoundResult(HostCheckpointRoundResultKind.Failed, cause, null,
                roundId, missing, detail, askBlock);

        /// <summary>The round cause a lane's refusal ends the round with: a trade, a station, or the general one.</summary>
        internal static HostCheckpointRoundCause CauseOfAskBlock(SaveAskBlock block)
        {
            switch (block)
            {
                case SaveAskBlock.TradeOpen:
                case SaveAskBlock.TradeInTransit:
                case SaveAskBlock.TradeItemsHeld:
                    return HostCheckpointRoundCause.TradeOpen;
                case SaveAskBlock.StationInUse:
                case SaveAskBlock.CraftSettling:
                    return HostCheckpointRoundCause.StationInUse;
                default:
                    return HostCheckpointRoundCause.AskRefused;
            }
        }

        private static string Bound(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var clean = new StringBuilder(Math.Min(text.Length, MaximumDetailCharacters));
            for (int i = 0; i < text.Length && clean.Length < MaximumDetailCharacters; i++)
                clean.Append(char.IsControl(text[i]) ? ' ' : text[i]);
            return clean.ToString();
        }
    }

    // --------------------------------------------------------------------------
    // The round

    /// <summary>
    /// The resumable record round that runs before <see cref="HostCheckpointCoordinator.Request"/>
    /// for a roster of more than the host. One round at a time, on the main thread:
    /// <list type="number">
    /// <item><see cref="TryOpen"/> asks the coordinator how the request would begin
    /// (<see cref="HostCheckpointCoordinator.Preflight"/>), so a request that would be answered
    /// at once freezes nobody. Then it reads the census, the live head and the parent, takes
    /// the writer hold (see <see cref="IsActive"/>), enters the freeze and asks every client for
    /// its body, each bound to the round id, the session, the parent head and the revision the
    /// parent's plus one. When an <see cref="IHostCheckpointAskPreparation"/> is given, it is called
    /// for a client right before that client's ask, and a client it refuses cannot be asked.</item>
    /// <item><see cref="Offer"/> takes a client's upload. A body that is stale, foreign, a
    /// duplicate or late is refused and changes nothing; the first body of a member stays.</item>
    /// <item><see cref="Step"/> runs once per frame. It re-reads the census and the live head;
    /// when every client has answered it binds the bodies to the composite record seam and calls
    /// the coordinator; when the deadline passes it fails and names who is missing.</item>
    /// </list>
    /// Every exit, whichever it is, thaws the freeze and then releases the hold, exactly once.
    /// An older copy of a client's character is never used: bodies belong to one round and are
    /// dropped with it. The round changes no state of the coordinator before it calls it.
    /// </summary>
    internal sealed class HostCheckpointRecordRound
    {
        private readonly object sync = new object();
        private readonly HostCheckpointCoordinator coordinator;
        private readonly HostCheckpointSeams seams;
        private readonly HostCheckpointCompositeRecords composite;
        private readonly IHostCheckpointRecordTransport transport;
        private readonly IHostCheckpointFreeze freeze;
        private readonly HostCheckpointRoundPolicy policy;
        private readonly Func<long> nowMilliseconds;
        private readonly Func<Guid> newRoundId;
        private readonly IHostCheckpointIntervalGuard intervalGuard;
        private readonly IHostCheckpointAskPreparation askPreparation;

        private Open current;
        private HostCheckpointRoundResult lastResult;

        private HostCheckpointRecordRound(HostCheckpointCoordinator ownedCoordinator,
            HostCheckpointSeams ownedSeams, HostCheckpointCompositeRecords records,
            IHostCheckpointRecordTransport askTransport, IHostCheckpointFreeze freezeSeam,
            HostCheckpointRoundPolicy roundPolicy, Func<long> clock, Func<Guid> roundIds,
            IHostCheckpointIntervalGuard guard, IHostCheckpointAskPreparation preparation)
        {
            coordinator = ownedCoordinator;
            seams = ownedSeams;
            composite = records;
            transport = askTransport;
            freeze = freezeSeam;
            policy = roundPolicy;
            nowMilliseconds = clock;
            newRoundId = roundIds;
            intervalGuard = guard;
            askPreparation = preparation;
        }

        /// <summary>
        /// Builds a round over one coordinator. The seams must be the ones the coordinator was
        /// built from, and their record seam must be a <see cref="HostCheckpointCompositeRecords"/>,
        /// because that is the seam that receives the bodies the round collects. The clock is a
        /// monotonic millisecond counter and the id source must return a fresh id every time;
        /// both default to the real ones. The interval guard is optional: with one, every round looks at the
        /// interval store before it freezes anyone and holds its writer until the round exits. The ask
        /// preparation is optional too: with one, every asked member is prepared right before its ask.
        /// </summary>
        internal static bool TryCreate(HostCheckpointCoordinator coordinator,
            HostCheckpointSeams seams, IHostCheckpointRecordTransport transport,
            IHostCheckpointFreeze freeze, HostCheckpointRoundPolicy policy,
            Func<long> nowMilliseconds, Func<Guid> newRoundId, out HostCheckpointRecordRound round,
            IHostCheckpointIntervalGuard guard = null,
            IHostCheckpointAskPreparation askPreparation = null)
        {
            round = null;
            var records = seams == null ? null : seams.Records as HostCheckpointCompositeRecords;
            if (coordinator == null || seams == null || !seams.IsComplete || records == null ||
                transport == null || freeze == null || policy == null) return false;
            if (nowMilliseconds == null)
            {
                Stopwatch clock = Stopwatch.StartNew();
                nowMilliseconds = () => clock.ElapsedMilliseconds;
            }
            round = new HostCheckpointRecordRound(coordinator, seams.Copy(), records, transport,
                freeze, policy, nowMilliseconds, newRoundId ?? Guid.NewGuid, guard, askPreparation);
            return true;
        }

        /// <summary>
        /// True from the moment a round claims the host until its last exit step has run. The
        /// service folds it into the writer hold, so an ordinary writer is refused for the
        /// whole round, and into the item hold, so the host decides nothing about anyone's items
        /// from the claim to the last exit step. Readable from any thread.
        /// </summary>
        internal bool IsActive
        {
            get { lock (sync) return current != null; }
        }

        internal Guid CurrentRoundId
        {
            get { lock (sync) return current == null ? Guid.Empty : current.RoundId; }
        }

        /// <summary>True while an open round's roster (the host and the players it asked) includes this actor.</summary>
        internal bool Includes(ulong steamId)
        {
            lock (sync) return current != null && !current.Exited && current.Census.ContainsActor(steamId);
        }

        /// <summary>The asked members that have not answered yet, ascending; empty with no round open.</summary>
        internal ulong[] CopyMissingMembers()
        {
            lock (sync) return current == null ? new ulong[0] : Missing(current);
        }

        /// <summary>The result of the most recent round that exited; null before the first.</summary>
        internal HostCheckpointRoundResult LastResult
        {
            get { lock (sync) return lastResult; }
        }

        /// <summary>
        /// Starts a round for one request. True means the round is open and
        /// <see cref="Step"/> must be called each frame; <paramref name="answer"/> is then null.
        /// False means no round is open and <paramref name="answer"/> is the request's final
        /// answer: the coordinator's own (Busy, Rejected, a coalesced or owed-slot Accepted, with
        /// nobody frozen) or the round's failure. An owed native slot is completed here and
        /// nothing else is captured; the caller asks again for a save of its own moment.
        /// </summary>
        internal bool TryOpen(HostCheckpointRequest request, out HostCheckpointRoundResult answer)
        {
            answer = null;
            if (!HostCheckpointMultiMember.IsEnabled)
            {
                answer = HostCheckpointRoundResult.Failed(HostCheckpointRoundCause.Disabled,
                    Guid.Empty, null, "saves with other players are not available");
                return false;
            }
            if (!coordinator.TryBeginRecordRoundOpening(request))
            {
                answer = HostCheckpointRoundResult.Answered(
                    HostCheckpointResult.Busy(HostCheckpointReason.InFlight), Guid.Empty);
                return false;
            }
            try { return TryOpenUnderReservation(request, out answer); }
            finally { coordinator.EndRecordRoundOpening(); }
        }

        private bool TryOpenUnderReservation(HostCheckpointRequest request,
            out HostCheckpointRoundResult answer)
        {
            answer = null;
            lock (sync)
            {
                if (current != null)
                {
                    answer = HostCheckpointRoundResult.Answered(
                        HostCheckpointResult.Busy(HostCheckpointReason.InFlight), Guid.Empty);
                    return false;
                }
            }

            HostCheckpointPreflight preflight = coordinator.Preflight(request,
                out HostCheckpointResult early);
            if (preflight == HostCheckpointPreflight.Answered)
            {
                answer = HostCheckpointRoundResult.Answered(early, Guid.Empty);
                return false;
            }
            if (preflight == HostCheckpointPreflight.CompletesOwedSlot)
            {
                answer = HostCheckpointRoundResult.Answered(
                    coordinator.RequestFromRecordRoundOpening(request), Guid.Empty);
                return false;
            }

            // Everything the round binds its asks to is read before anyone is frozen.
            if (!TryReadCensus(out HostCheckpointCensus census))
            {
                answer = Fail(HostCheckpointRoundCause.AuthorityLost, null, "the session could not be read");
                return false;
            }
            CampaignRevisionReference head = ReadLiveHead();
            if (head == null)
            {
                answer = Fail(HostCheckpointRoundCause.HeadChanged, null, "the campaign head could not be read");
                return false;
            }
            var asked = new List<ulong>(census.RosterCount);
            for (int i = 0; i < census.RosterCount; i++)
                if (census.GetRosterMember(i) != census.HostSteamId)
                    asked.Add(census.GetRosterMember(i));
            if (!TryReadParentFacts(head, census, asked, out ulong[] expected, out answer))
                return false;

            // The interval store is looked at, and its writer held, before anyone is frozen: a
            // campaign with an interval cannot be saved with an empty closing receipt set, and that
            // is known before a single player is asked for a body.
            if (!TryHoldInterval(head, out IDisposable intervalHold, out answer))
                return false;

            Guid roundId;
            try { roundId = newRoundId(); }
            catch (Exception)
            {
                ReleaseHold(intervalHold);
                answer = Fail(HostCheckpointRoundCause.Fault, null, "the round id source threw");
                return false;
            }
            if (roundId == Guid.Empty)
            {
                ReleaseHold(intervalHold);
                answer = Fail(HostCheckpointRoundCause.InvalidOutput, null, "no round id");
                return false;
            }

            var open = new Open(roundId, request, census, head, asked.ToArray(), expected,
                nowMilliseconds());
            open.IntervalHold = intervalHold;
            lock (sync)
            {
                if (current != null)
                {
                    ReleaseHold(intervalHold);
                    answer = HostCheckpointRoundResult.Answered(
                        HostCheckpointResult.Busy(HostCheckpointReason.InFlight), Guid.Empty);
                    return false;
                }
                current = open;
            }

            // The host's own escrow is prepared as a member is, but before anyone is frozen: a trade,
            // chest or personal item it still holds, or a parked refund, ends the round here. The round
            // has no ask to send the host, so the preparation is the only check it gets.
            if (!TryPrepareAsk(open, census.HostSteamId, out answer))
                return false;

            // From here the writer hold covers the round, and every failure leaves through Exit.
            string refusal = null;
            bool entered;
            open.FreezeEntered = true;
            try { entered = freeze.TryEnter(roundId, census.CopyRoster(), out refusal); }
            catch (Exception)
            {
                answer = Exit(open, HostCheckpointRoundResult.Failed(HostCheckpointRoundCause.Fault,
                    roundId, null, "the freeze threw"));
                return false;
            }
            if (!entered)
            {
                open.FreezeEntered = false;
                answer = Exit(open, HostCheckpointRoundResult.Failed(
                    HostCheckpointRoundCause.FreezeRefused, roundId, null,
                    string.IsNullOrEmpty(refusal) ? "the world would not freeze" : refusal));
                return false;
            }

            for (int i = 0; i < open.Asked.Length; i++)
            {
                if (!HostCheckpointRecordAsk.TryCreate(roundId, census.AcceptedSessionId, head,
                        open.Asked[i], open.Expected[i], out HostCheckpointRecordAsk ask))
                {
                    answer = Exit(open, HostCheckpointRoundResult.Failed(
                        HostCheckpointRoundCause.InvalidOutput, roundId,
                        new[] { open.Asked[i] }, "an ask could not be formed"));
                    return false;
                }
                if (!TryPrepareAsk(open, open.Asked[i], out answer))
                    return false;
                string why = null;
                bool sent;
                try { sent = transport.TryAsk(ask, out why); }
                catch (Exception)
                {
                    sent = false;
                    why = "the transport threw";
                }
                lock (sync)
                {
                    // An ask may be answered, or the round cancelled, before it returns.
                    if (open.Exited)
                    {
                        answer = lastResult;
                        return false;
                    }
                }
                if (!sent)
                {
                    answer = Exit(open, HostCheckpointRoundResult.Failed(
                        HostCheckpointRoundCause.AskRefused, roundId, new[] { open.Asked[i] },
                        string.IsNullOrEmpty(why) ? "the player could not be asked" : why));
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Takes one client's body. It is kept only when it is that client's own body for this
        /// round, one revision up, and the member has not answered; anything else is refused
        /// and changes nothing, and a refused body never counts as an answer.
        /// </summary>
        internal HostCheckpointOffer Offer(HostCheckpointUploadedBody upload)
        {
            if (upload == null) return HostCheckpointOffer.Malformed;
            long now = nowMilliseconds();
            lock (sync)
            {
                Open open = current;
                if (open == null || open.Exited || open.Running)
                    return HostCheckpointOffer.NotCollecting;
                bool complete = open.Bodies.Count == open.Asked.Length;
                if (!complete && Elapsed(now, open.StartedMilliseconds) >= policy.DeadlineMilliseconds)
                    return HostCheckpointOffer.NotCollecting;
                if (upload.RoundId != open.RoundId) return HostCheckpointOffer.WrongRound;
                if (upload.SessionId != open.Census.AcceptedSessionId)
                    return HostCheckpointOffer.WrongSession;
                if (!upload.ParentHead.Equals(open.Head)) return HostCheckpointOffer.WrongHead;
                int index = Array.BinarySearch(open.Asked, upload.OwnerSteamId);
                if (index < 0) return HostCheckpointOffer.NotAsked;
                if (upload.SenderSteamId != upload.OwnerSteamId)
                    return HostCheckpointOffer.SenderNotOwner;
                if (upload.ExpectedRevision != open.Expected[index])
                    return HostCheckpointOffer.WrongRevision;
                if (open.Bodies.ContainsKey(upload.OwnerSteamId)) return HostCheckpointOffer.Duplicate;
                open.Bodies.Add(upload.OwnerSteamId, upload);
                return HostCheckpointOffer.Accepted;
            }
        }

        /// <summary>
        /// One frame of the open round. It returns null while the round keeps collecting and
        /// the round's final result the moment it exits, after the freeze and the hold are
        /// released. With no round open it does nothing.
        /// </summary>
        internal HostCheckpointRoundResult Step()
        {
            Open open;
            lock (sync)
            {
                open = current;
                if (open == null || open.Exited || open.Stepping) return null;
                open.Stepping = true;
            }

            HostCheckpointRoundResult result;
            try { result = Advance(open); }
            catch (Exception)
            {
                result = HostCheckpointRoundResult.Failed(HostCheckpointRoundCause.Fault,
                    open.RoundId, Missing(open), "unexpected failure");
            }
            lock (sync) open.Stepping = false;
            return result == null ? null : Exit(open, result);
        }

        /// <summary>
        /// Ends the open round from outside (the session ended, the host replaced it). While it
        /// is still collecting, it exits at once as Cancelled and the freeze and the hold are
        /// released before this returns. Once the coordinator is running, the coordinator is
        /// aborted on the same terms as <see cref="HostCheckpointCoordinator.Abort"/> and the
        /// round exits with its answer. Returns the exit result, or null when it did not exit.
        /// </summary>
        internal HostCheckpointRoundResult Cancel(HostCheckpointAbortReason reason)
        {
            Open open;
            bool running;
            bool stepping;
            lock (sync)
            {
                open = current;
                if (open == null || open.Exited) return null;
                open.CancelRequested = true;
                open.CancelReason = reason;
                running = open.Running;
                stepping = open.Stepping;
            }
            if (running)
            {
                coordinator.Abort(reason);
                return null;
            }
            if (stepping) return null;
            return Exit(open, HostCheckpointRoundResult.Failed(HostCheckpointRoundCause.Cancelled,
                open.RoundId, Missing(open), "cancelled (" + reason + ")"));
        }

        // ------------------------------------------------------------------------

        private HostCheckpointRoundResult Advance(Open open)
        {
            if (open.CancelRequested)
                return HostCheckpointRoundResult.Failed(HostCheckpointRoundCause.Cancelled,
                    open.RoundId, Missing(open), "cancelled (" + open.CancelReason + ")");

            HostCheckpointRoundCause authority = CheckAuthority(open);
            if (authority != HostCheckpointRoundCause.None)
                return HostCheckpointRoundResult.Failed(authority, open.RoundId, Missing(open),
                    authority == HostCheckpointRoundCause.CensusChanged
                        ? "the players changed during the save"
                        : "the session changed during the save");
            CampaignRevisionReference head = ReadLiveHead();
            if (head == null || !head.Equals(open.Head))
                return HostCheckpointRoundResult.Failed(HostCheckpointRoundCause.HeadChanged,
                    open.RoundId, Missing(open), "the campaign moved on during the save");

            HostCheckpointRoundBodies bodies = null;
            lock (sync)
            {
                if (open.CancelRequested)
                    return HostCheckpointRoundResult.Failed(HostCheckpointRoundCause.Cancelled,
                        open.RoundId, Missing(open), "cancelled (" + open.CancelReason + ")");
                if (open.Bodies.Count == open.Asked.Length)
                {
                    bodies = HostCheckpointRoundBodies.Create(open.RoundId,
                        open.Census.AcceptedSessionId, open.Head, open.Bodies);
                    open.Running = true;
                }
            }
            if (bodies != null) return RunCoordinator(open, bodies);

            if (Elapsed(nowMilliseconds(), open.StartedMilliseconds) >= policy.DeadlineMilliseconds)
            {
                ulong[] missing = Missing(open);
                return HostCheckpointRoundResult.Failed(HostCheckpointRoundCause.Deadline,
                    open.RoundId, missing, "no body within " + policy.DeadlineMilliseconds +
                    " ms from " + string.Join(", ",
                        Array.ConvertAll(missing, id => id.ToString(CultureInfo.InvariantCulture))));
            }
            return null;
        }

        private HostCheckpointRoundResult RunCoordinator(Open open, HostCheckpointRoundBodies bodies)
        {
            HostCheckpointResult answer;
            using (composite.Bind(bodies))
                answer = coordinator.Request(open.Request);
            return HostCheckpointRoundResult.Answered(answer, open.RoundId);
        }

        // The one call site of the ask preparation. A refusal, or a throw, exits the round naming that member
        // (as a trade, as a station, or as AskRefused, by the kind of block the lane gave); a round that exited
        // during the call answers with its own result. Returns true when the member may be asked (or nothing is
        // registered), and then answer is left unset.
        private bool TryPrepareAsk(Open open, ulong memberSteamId, out HostCheckpointRoundResult answer)
        {
            answer = null;
            if (askPreparation == null)
                return true;
            string preparationRefusal = null;
            SaveAskBlock block = SaveAskBlock.None;
            bool prepared;
            try { prepared = askPreparation.TryPrepare(open.RoundId, memberSteamId, out preparationRefusal, out block); }
            catch (Exception)
            {
                prepared = false;
                preparationRefusal = "the player could not be prepared for the ask";
                block = SaveAskBlock.Other;
            }
            lock (sync)
            {
                // A preparation may cancel the round before it returns: the round has exited once, and
                // nobody is asked.
                if (open.Exited)
                {
                    answer = lastResult;
                    return false;
                }
            }
            if (prepared)
                return true;
            if (block == SaveAskBlock.None || !Enum.IsDefined(typeof(SaveAskBlock), block))
                block = SaveAskBlock.Other;
            answer = Exit(open, HostCheckpointRoundResult.Failed(
                HostCheckpointRoundResult.CauseOfAskBlock(block), open.RoundId, new[] { memberSteamId },
                string.IsNullOrEmpty(preparationRefusal)
                    ? "the player could not be prepared for the ask"
                    : preparationRefusal,
                block));
            return false;
        }

        // The single exit: it thaws the freeze first and releases the hold last, so a writer
        // stays refused until the world is thawed. It runs its steps exactly once.
        private HostCheckpointRoundResult Exit(Open open, HostCheckpointRoundResult result)
        {
            lock (sync)
            {
                if (open.Exited) return lastResult ?? result;
                open.Exited = true;
                open.Running = false;
                open.Bodies.Clear();
                lastResult = result;
            }
            try
            {
                if (open.FreezeEntered) freeze.Release(open.RoundId);
            }
            catch (Exception)
            {
                // A freeze that fails to thaw must not keep the hold: the writers' refusal
                // would then outlast a save nobody is running.
            }
            finally
            {
                // The interval writer is held until the publish outcome is known, which is here;
                // it goes after the thaw and before the writers' hold.
                IDisposable intervalHold = open.IntervalHold;
                open.IntervalHold = null;
                ReleaseHold(intervalHold);
                lock (sync)
                {
                    if (ReferenceEquals(current, open)) current = null;
                }
            }
            return result;
        }

        private HostCheckpointRoundCause CheckAuthority(Open open)
        {
            if (!TryReadCensus(out HostCheckpointCensus now)) return HostCheckpointRoundCause.AuthorityLost;
            HostCheckpointCensus frozen = open.Census;
            if (now.AcceptedSessionId != frozen.AcceptedSessionId ||
                now.HostSteamId != frozen.HostSteamId || !now.LocalIsHost ||
                now.LocalActorSteamId != frozen.HostSteamId)
                return HostCheckpointRoundCause.AuthorityLost;
            return now.SameRoster(frozen)
                ? HostCheckpointRoundCause.None
                : HostCheckpointRoundCause.CensusChanged;
        }

        // What the round reads from the parent before anyone freezes: the revision each asked member
        // will have (the parent's plus one; a member the parent does not carry has nothing to advance),
        // and for every player in the roster, the host included, whether its record carries tracked
        // story items (artifact projections). A live capture does not re-derive those across revisions,
        // so such a record cannot be re-recorded; the player is named now, not after the freeze.
        private bool TryReadParentFacts(CampaignRevisionReference head, HostCheckpointCensus census,
            List<ulong> asked, out ulong[] expected, out HostCheckpointRoundResult failure)
        {
            expected = new ulong[asked.Count];
            failure = null;

            IHostCheckpointParent parent = null;
            try
            {
                string refusal;
                bool opened;
                try { opened = seams.Parents.TryOpen(head, out parent, out refusal); }
                catch (Exception)
                {
                    failure = Fail(HostCheckpointRoundCause.Fault, null, "the parent source threw");
                    return false;
                }
                if (!opened || parent == null)
                {
                    failure = Fail(HostCheckpointRoundCause.ParentUnavailable, null,
                        string.IsNullOrEmpty(refusal) ? "the parent checkpoint could not be reopened" : refusal);
                    return false;
                }
                CheckpointManifest manifest = parent.Manifest;
                if (manifest == null ||
                    !CheckpointManifestCodec.TryGetReference(manifest,
                        out CampaignRevisionReference reference, out _) ||
                    !reference.Equals(head))
                {
                    failure = Fail(HostCheckpointRoundCause.InvalidOutput, null,
                        "the reopened parent is not the live head");
                    return false;
                }
                for (int i = 0; i < asked.Count; i++)
                {
                    if (!manifest.TryGetCharacter(asked[i], out CheckpointCharacterReference record) ||
                        record == null)
                    {
                        failure = Fail(HostCheckpointRoundCause.MemberNotEnrolled,
                            new[] { asked[i] }, "a player is not enrolled in the campaign checkpoint yet");
                        return false;
                    }
                    if (record.Revision == ulong.MaxValue)
                    {
                        failure = Fail(HostCheckpointRoundCause.InvalidOutput,
                            new[] { asked[i] }, "a player's record cannot advance");
                        return false;
                    }
                    expected[i] = record.Revision + 1UL;
                }
                return TryCheckStoryItemCustody(parent, manifest, census, out failure);
            }
            finally
            {
                if (parent != null)
                {
                    try { parent.Dispose(); }
                    catch (Exception) { }
                }
            }
        }

        // Every player whose record in the parent holds artifact projections is named, in the roster's
        // ascending order, and the round fails before the freeze. A record that cannot be read here is
        // left to the coordinator, which reads it again under the cut and refuses it by itself.
        private bool TryCheckStoryItemCustody(IHostCheckpointParent parent, CheckpointManifest manifest,
            HostCheckpointCensus census, out HostCheckpointRoundResult failure)
        {
            failure = null;
            var holders = new List<ulong>(census.RosterCount);
            for (int i = 0; i < census.RosterCount; i++)
            {
                ulong member = census.GetRosterMember(i);
                if (!manifest.TryGetCharacter(member, out CheckpointCharacterReference _)) continue;
                bool carries;
                try
                {
                    carries = parent.TryReadCharacterRecord(member, out byte[] bytes) &&
                        CampaignCharacterRecordCodec.TryDecodeOpaque(bytes,
                            out CampaignCharacterRecordFrame frame, out _) && frame != null &&
                        CampaignCharacterRecordCodec.IsCapsuleEncodingVersion(frame.EncodingVersion) &&
                        frame.ArtifactProjections != null && frame.ArtifactProjections.Count != 0;
                }
                catch (Exception)
                {
                    failure = Fail(HostCheckpointRoundCause.Fault, null, "the parent source threw");
                    return false;
                }
                if (carries) holders.Add(member);
            }
            if (holders.Count == 0) return true;
            failure = Fail(HostCheckpointRoundCause.ArtifactCustody, holders.ToArray(),
                "a player's record holds tracked story items this version cannot save yet");
            return false;
        }

        // The guard looks and holds first, then the round decides: an interval, or a store it could
        // not read, ends the round before it began. With no guard the round does not look (the
        // coordinator still checks its receipts under the cut).
        private bool TryHoldInterval(CampaignRevisionReference head, out IDisposable hold,
            out HostCheckpointRoundResult failure)
        {
            hold = null;
            failure = null;
            if (intervalGuard == null) return true;

            HostCheckpointIntervalEvidence evidence;
            string refusal;
            bool held;
            try { held = intervalGuard.TryHold(head, out hold, out evidence, out refusal); }
            catch (Exception)
            {
                ReleaseHold(hold);
                hold = null;
                failure = Fail(HostCheckpointRoundCause.IntervalUnreadable, null,
                    "the interval store could not be held");
                return false;
            }
            if (!held || hold == null)
            {
                ReleaseHold(hold);
                hold = null;
                failure = Fail(HostCheckpointRoundCause.IntervalUnreadable, null,
                    string.IsNullOrEmpty(refusal) ? "the interval store could not be held" : refusal);
                return false;
            }
            if (evidence == HostCheckpointIntervalEvidence.Absent) return true;

            ReleaseHold(hold);
            hold = null;
            failure = evidence == HostCheckpointIntervalEvidence.Present
                ? Fail(HostCheckpointRoundCause.IntervalPresent, null,
                    "the campaign has an actor-operation interval")
                : Fail(HostCheckpointRoundCause.IntervalUnreadable, null,
                    string.IsNullOrEmpty(refusal) ? "the interval store could not be read" : refusal);
            return false;
        }

        private static void ReleaseHold(IDisposable hold)
        {
            if (hold == null) return;
            try { hold.Dispose(); }
            catch (Exception) { }
        }

        private ulong[] Missing(Open open)
        {
            lock (sync)
            {
                var missing = new List<ulong>(open.Asked.Length);
                for (int i = 0; i < open.Asked.Length; i++)
                    if (!open.Bodies.ContainsKey(open.Asked[i])) missing.Add(open.Asked[i]);
                return missing.ToArray();
            }
        }

        private static HostCheckpointRoundResult Fail(HostCheckpointRoundCause cause, ulong[] missing,
            string detail)
            => HostCheckpointRoundResult.Failed(cause, Guid.Empty, missing, detail);

        private bool TryReadCensus(out HostCheckpointCensus census)
        {
            census = null;
            try
            {
                return seams.Census.TryRead(out census) && census != null;
            }
            catch (Exception)
            {
                census = null;
                return false;
            }
        }

        private CampaignRevisionReference ReadLiveHead()
        {
            try
            {
                return seams.LiveHead.TryRead(out CampaignRevisionReference head) ? head : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static long Elapsed(long now, long then)
        {
            long elapsed = now - then;
            return elapsed < 0L ? 0L : elapsed;
        }

        // Everything one open round holds. It is dropped, bodies and all, when the round exits.
        private sealed class Open
        {
            internal readonly Guid RoundId;
            internal readonly HostCheckpointRequest Request;
            internal readonly HostCheckpointCensus Census;
            internal readonly CampaignRevisionReference Head;
            internal readonly ulong[] Asked;
            internal readonly ulong[] Expected;
            internal readonly long StartedMilliseconds;
            internal readonly Dictionary<ulong, HostCheckpointUploadedBody> Bodies =
                new Dictionary<ulong, HostCheckpointUploadedBody>();
            internal bool FreezeEntered;
            internal IDisposable IntervalHold;
            internal bool Running;
            internal bool Stepping;
            internal bool Exited;
            internal bool CancelRequested;
            internal HostCheckpointAbortReason CancelReason;

            internal Open(Guid roundId, HostCheckpointRequest request, HostCheckpointCensus census,
                CampaignRevisionReference head, ulong[] asked, ulong[] expected, long started)
            {
                RoundId = roundId;
                Request = request;
                Census = census;
                Head = head;
                Asked = asked;
                Expected = expected;
                StartedMilliseconds = started;
            }
        }
    }
}
