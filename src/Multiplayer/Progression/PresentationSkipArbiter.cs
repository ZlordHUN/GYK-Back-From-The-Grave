using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// How a shared presentation may be skipped. Zero is the refused value, so a
    /// default-initialised machine never opens a skip. Only one mode exists; the enum
    /// is here so that a party vote can later be added as a value instead of a rewrite.
    /// </summary>
    public enum SkipMode : byte
    {
        None = 0,

        /// <summary>The host grants the skip to one player at a time; that player's hold decides.</summary>
        SingleOwner = 1
    }

    /// <summary>
    /// Why per-intro skip state was dropped. Only <see cref="IntroStarted"/> opens the
    /// skip; every other value, including zero and any undeclared one, leaves it closed.
    /// </summary>
    public enum SkipResetCause : byte
    {
        None = 0,
        IntroStarted = 1,
        IntroEnded = 2,
        SessionEnded = 3
    }

    /// <summary>
    /// Why an input changed nothing. One cause per refusal so the caller can log it.
    /// Values are numbered from zero without gaps. They are never persisted or sent, so a value
    /// retired by an earlier slice is removed and the rest are renumbered.
    /// </summary>
    public enum SkipFault : byte
    {
        None = 0,

        /// <summary>No intro is open on this machine, or the mode is not supported.</summary>
        NotEligible = 1,

        /// <summary>The intro was already skipped here; nothing else applies to it.</summary>
        AlreadyCommitted = 2,

        /// <summary>A commit after the commit: the skip happens once.</summary>
        DuplicateCommit = 3,

        /// <summary>A sender of zero, or a frame that claims to come from this machine.</summary>
        InvalidSender = 4,

        /// <summary>An owner of zero.</summary>
        InvalidOwner = 5,

        /// <summary>Attempt zero, which no peer issues.</summary>
        InvalidAttempt = 6,

        /// <summary>A time that is not a finite number.</summary>
        InvalidTime = 7,

        /// <summary>A progress that is not a finite number.</summary>
        InvalidProgress = 8,

        /// <summary>The sender speaks for another player, or is not the granted owner.</summary>
        SenderNotOwner = 9,

        /// <summary>A grant or release that did not come from the host.</summary>
        SenderNotHost = 10,

        /// <summary>The input names an owner or attempt that is not the current grant.</summary>
        NoMatchingGrant = 11,

        /// <summary>Another player holds the skip.</summary>
        RemoteOwnerActive = 12,

        /// <summary>The local input was held through somebody else's attempt and must be released first.</summary>
        BlockedUntilRelease = 13,

        /// <summary>The local player already has a request or a grant outstanding.</summary>
        AttemptInProgress = 14,

        /// <summary>The local hold has not been reported complete.</summary>
        HoldIncomplete = 15,

        /// <summary>A progress below the one already shown.</summary>
        ProgressRegressed = 16,

        /// <summary>
        /// A terminal skip from a sender who does not participate in the current presentation.
        /// Decision 57: any participant may skip, not only the owner; a non-participant may not.
        /// </summary>
        NotParticipant = 17
    }

    /// <summary>What the host has to send after an input. Zero is "send nothing".</summary>
    public enum HostSkipAction : byte
    {
        None = 0,

        /// <summary>Broadcast Grant for the decision's owner and attempt.</summary>
        Grant = 1,

        /// <summary>
        /// Broadcast Grant for the owner already in place, so late or repeated requests
        /// converge on it.
        /// </summary>
        ReannounceIncumbent = 2,

        /// <summary>Broadcast Release for the decision's owner and attempt.</summary>
        Release = 3,

        /// <summary>Skip locally and re-broadcast the commit as the host.</summary>
        AcceptAndRebroadcast = 4
    }

    /// <summary>What a peer has to do after an input. Zero is "nothing".</summary>
    public enum ClientSkipAction : byte
    {
        None = 0,

        /// <summary>Send Request for the local attempt to the host.</summary>
        SendRequest = 1,

        /// <summary>Send Cancel for the local attempt to the host.</summary>
        SendCancel = 2,

        /// <summary>Broadcast Progress for the local attempt.</summary>
        SendProgress = 3,

        /// <summary>The host granted the local attempt: start the hold timer.</summary>
        BeginHold = 4,

        /// <summary>The local hold is over without a skip: stop the hold timer.</summary>
        EndHold = 5,

        /// <summary>Skip the intro on this machine.</summary>
        Skip = 6,

        /// <summary>An owner that fell silent was dropped locally.</summary>
        ClearStaleOwner = 7,

        /// <summary>
        /// The local owner completed its hold: send the commit to the host. Nothing is skipped
        /// here; the skip happens when the host's re-broadcast arrives.
        /// </summary>
        SendCommit = 8
    }

    /// <summary>The host arbiter's answer to one input.</summary>
    public readonly struct HostSkipDecision
    {
        public readonly HostSkipAction Action;
        public readonly SkipFault Fault;
        public readonly ulong OwnerSteamId;
        public readonly uint AttemptId;

        internal HostSkipDecision(HostSkipAction action, SkipFault fault, ulong ownerSteamId, uint attemptId)
        {
            Action = action;
            Fault = fault;
            OwnerSteamId = ownerSteamId;
            AttemptId = attemptId;
        }

        /// <summary>True when the input was valid for the current state, whether or not anything is sent.</summary>
        public bool Accepted => Fault == SkipFault.None;
    }

    /// <summary>A peer view's answer to one input.</summary>
    public readonly struct ClientSkipDecision
    {
        public readonly ClientSkipAction Action;
        public readonly SkipFault Fault;
        public readonly ulong OwnerSteamId;
        public readonly uint AttemptId;
        public readonly float Progress;

        internal ClientSkipDecision(
            ClientSkipAction action,
            SkipFault fault,
            ulong ownerSteamId,
            uint attemptId,
            float progress)
        {
            Action = action;
            Fault = fault;
            OwnerSteamId = ownerSteamId;
            AttemptId = attemptId;
            Progress = progress;
        }

        /// <summary>True when the input was valid for the current state, even if nothing is to be done.</summary>
        public bool Accepted => Fault == SkipFault.None;
    }

    /// <summary>
    /// Constants and arithmetic shared by the two skip machines. The four timings repeat
    /// the literals of the shipped hold-to-skip handler so that routing it through these
    /// machines changes no timing; <see cref="ClientOwnerStaleSeconds"/> is new, because
    /// the shipped handler lets only the host give up on a silent owner.
    /// </summary>
    public static class PresentationSkipArbiter
    {
        /// <summary>How long the owner must hold before its skip commits.</summary>
        public const float HoldDurationSeconds = 3f;

        /// <summary>How often an unanswered request is repeated.</summary>
        public const float RequestRetryIntervalSeconds = 0.5f;

        /// <summary>How often the owner reports its hold.</summary>
        public const float ProgressBroadcastIntervalSeconds = 0.1f;

        /// <summary>How long the host waits for a sign of life from the owner before releasing it.</summary>
        public const float OwnerTimeoutSeconds = 1.5f;

        /// <summary>
        /// How long a peer keeps an owner it has heard nothing from. Twice the host's
        /// timeout, so the host's release normally arrives first and this only decides
        /// when that release never comes.
        /// </summary>
        public const float ClientOwnerStaleSeconds = 3f;

        /// <summary>
        /// The participant rule for a terminal skip (decision 57). The caller reads whether the
        /// sender participates and passes only that answer, so the arbiter holds no set. Zero
        /// is refused as an invalid sender; a non-participant is refused as
        /// <see cref="SkipFault.NotParticipant"/>; a participant is accepted whoever owns the skip.
        /// </summary>
        public static SkipFault JudgeParticipantSkip(ulong sender, bool senderIsParticipant)
        {
            if (sender == 0UL)
                return SkipFault.InvalidSender;
            return senderIsParticipant ? SkipFault.None : SkipFault.NotParticipant;
        }

        public static bool IsSupported(SkipMode mode)
        {
            return mode == SkipMode.SingleOwner;
        }

        /// <summary>
        /// The next attempt id after <paramref name="last"/>; zero is skipped because it
        /// means "no attempt".
        /// </summary>
        public static uint NextAttemptId(uint last)
        {
            uint next = unchecked(last + 1u);
            if (next == 0u)
                next = 1u;
            return next;
        }

        /// <summary>
        /// Hold progress in 0..1 after <paramref name="heldSeconds"/>; a time that is not a
        /// number is no progress.
        /// </summary>
        public static float HoldProgress(float heldSeconds)
        {
            if (float.IsNaN(heldSeconds))
                return 0f;
            return Clamp01(heldSeconds / HoldDurationSeconds);
        }

        internal static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        internal static float Clamp01(float value)
        {
            if (value < 0f)
                return 0f;
            return value > 1f ? 1f : value;
        }
    }

    /// <summary>
    /// The host's side of skip ownership: at most one owner, one attempt, and one
    /// accepted commit per intro. It exists so that a skip can only come from the
    /// player the host granted it to, and so that an owner who goes silent, cancels
    /// or leaves always gives the skip back. Time is passed in; nothing here reads a
    /// clock, and the only peer it remembers is the current owner.
    /// </summary>
    public sealed class HostSkipArbiter
    {
        private readonly SkipMode mode;
        private bool eligible;
        private bool committed;
        private ulong ownerSteamId;
        private uint attemptId;
        private float lastActivityAt;

        /// <summary>Starts closed: nothing is granted until <see cref="Reset"/> opens an intro.</summary>
        public HostSkipArbiter(SkipMode mode)
        {
            this.mode = mode;
        }

        public SkipMode Mode => mode;
        public bool Eligible => eligible;
        public bool Committed => committed;
        public ulong OwnerSteamId => ownerSteamId;
        public uint AttemptId => attemptId;
        public float LastActivityAt => lastActivityAt;

        /// <summary>
        /// A player asks for the skip. A request is only taken from the player it names.
        /// With no owner it is granted; otherwise the incumbent is announced again, which
        /// is what makes simultaneous and repeated requests converge on one owner.
        /// </summary>
        public HostSkipDecision OnRequest(ulong sender, ulong owner, uint attempt, float now)
        {
            SkipFault fault = Admit(sender);
            if (fault != SkipFault.None)
                return Refuse(fault);
            if (sender != owner)
                return Refuse(SkipFault.SenderNotOwner);
            if (attempt == 0u)
                return Refuse(SkipFault.InvalidAttempt);
            if (!PresentationSkipArbiter.IsFinite(now))
                return Refuse(SkipFault.InvalidTime);

            if (ownerSteamId == 0UL)
            {
                ownerSteamId = owner;
                attemptId = attempt;
                lastActivityAt = now;
                return new HostSkipDecision(HostSkipAction.Grant, SkipFault.None, owner, attempt);
            }

            if (ownerSteamId == owner && attemptId == attempt)
                lastActivityAt = now;
            return new HostSkipDecision(HostSkipAction.ReannounceIncumbent, SkipFault.None, ownerSteamId, attemptId);
        }

        /// <summary>The owner gives the skip back. Anything but the exact owner and attempt is ignored.</summary>
        public HostSkipDecision OnCancel(ulong sender, ulong owner, uint attempt)
        {
            SkipFault fault = Admit(sender);
            if (fault != SkipFault.None)
                return Refuse(fault);
            if (sender != owner)
                return Refuse(SkipFault.SenderNotOwner);
            if (ownerSteamId != owner || attemptId != attempt)
                return Refuse(SkipFault.NoMatchingGrant);
            return ReleaseOwner();
        }

        /// <summary>A sign of life from the owner. Only the exact owner and attempt postpone the timeout.</summary>
        public HostSkipDecision OnProgress(ulong sender, ulong owner, uint attempt, float progress, float now)
        {
            SkipFault fault = Admit(sender);
            if (fault != SkipFault.None)
                return Refuse(fault);
            if (sender != owner)
                return Refuse(SkipFault.SenderNotOwner);
            if (ownerSteamId != owner || attemptId != attempt)
                return Refuse(SkipFault.NoMatchingGrant);
            if (!PresentationSkipArbiter.IsFinite(progress))
                return Refuse(SkipFault.InvalidProgress);
            if (!PresentationSkipArbiter.IsFinite(now))
                return Refuse(SkipFault.InvalidTime);

            lastActivityAt = now;
            return new HostSkipDecision(HostSkipAction.None, SkipFault.None, ownerSteamId, attemptId);
        }

        /// <summary>
        /// The terminal skip, judged by the participant rule (decision 57). Any participant
        /// may end the intro, not only the owner; a non-participant, a stranger or a zero
        /// sender is refused. Accepted once per intro, and only while the intro is open.
        /// The caller reads whether the sender is in the presentation's participant set.
        /// </summary>
        public HostSkipDecision OnCommit(ulong sender, bool senderIsParticipant, float now)
        {
            if (!eligible)
                return Refuse(SkipFault.NotEligible);
            if (committed)
                return Refuse(SkipFault.DuplicateCommit);
            SkipFault fault = PresentationSkipArbiter.JudgeParticipantSkip(sender, senderIsParticipant);
            if (fault != SkipFault.None)
                return Refuse(fault);
            if (!PresentationSkipArbiter.IsFinite(now))
                return Refuse(SkipFault.InvalidTime);

            var decision = new HostSkipDecision(
                HostSkipAction.AcceptAndRebroadcast, SkipFault.None, ownerSteamId, attemptId);
            ClearGrant();
            committed = true;
            return decision;
        }

        /// <summary>
        /// Releases an owner the host has heard nothing from for longer than
        /// <see cref="PresentationSkipArbiter.OwnerTimeoutSeconds"/>. A clock that runs
        /// backwards restarts the wait instead of extending it without bound.
        /// </summary>
        public HostSkipDecision Tick(float now)
        {
            if (!PresentationSkipArbiter.IsFinite(now))
                return Refuse(SkipFault.InvalidTime);
            if (!eligible || committed || ownerSteamId == 0UL)
                return default(HostSkipDecision);
            if (now < lastActivityAt)
            {
                lastActivityAt = now;
                return default(HostSkipDecision);
            }

            if (now - lastActivityAt > PresentationSkipArbiter.OwnerTimeoutSeconds)
                return ReleaseOwner();
            return default(HostSkipDecision);
        }

        /// <summary>A departed owner cannot finish its hold, so its grant ends with it.</summary>
        public HostSkipDecision OnPeerLeft(ulong steamId)
        {
            if (steamId == 0UL)
                return Refuse(SkipFault.InvalidSender);
            if (!eligible || committed || ownerSteamId != steamId)
                return default(HostSkipDecision);
            return ReleaseOwner();
        }

        /// <summary>
        /// Drops everything about the current intro. Returns a release when an open
        /// grant was dropped, so the host can tell peers instead of leaving them to
        /// their own staleness timer.
        /// </summary>
        public HostSkipDecision Reset(SkipResetCause cause)
        {
            HostSkipDecision decision = eligible && !committed && ownerSteamId != 0UL
                ? new HostSkipDecision(HostSkipAction.Release, SkipFault.None, ownerSteamId, attemptId)
                : default(HostSkipDecision);
            ClearGrant();
            committed = false;
            eligible = cause == SkipResetCause.IntroStarted && PresentationSkipArbiter.IsSupported(mode);
            return decision;
        }

        private SkipFault Admit(ulong sender)
        {
            if (!eligible)
                return SkipFault.NotEligible;
            if (committed)
                return SkipFault.AlreadyCommitted;
            return sender == 0UL ? SkipFault.InvalidSender : SkipFault.None;
        }

        private HostSkipDecision ReleaseOwner()
        {
            var decision = new HostSkipDecision(HostSkipAction.Release, SkipFault.None, ownerSteamId, attemptId);
            ClearGrant();
            return decision;
        }

        private void ClearGrant()
        {
            ownerSteamId = 0UL;
            attemptId = 0u;
            lastActivityAt = 0f;
        }

        private static HostSkipDecision Refuse(SkipFault fault)
        {
            return new HostSkipDecision(HostSkipAction.None, fault, 0UL, 0u);
        }
    }

    /// <summary>
    /// One machine's view of the skip: its own request and hold, the owner the host
    /// announced, and whether the intro has been skipped here. The host's machine runs
    /// one too, fed with the arbiter's decisions as if the host had sent them. Grants and
    /// releases are believed only from the host, progress only from the owner, and the
    /// skip happens at most once. Every state it can be left in is undone by releasing
    /// the input and letting time pass, so no lost frame can block the player for good.
    /// </summary>
    public sealed class ClientSkipView
    {
        private readonly ulong localSteamId;
        private readonly SkipMode mode;
        private uint lastIssuedAttempt;
        private bool eligible;
        private bool committed;
        private bool awaitingGrant;
        private uint localAttempt;
        private float nextRequestAt;
        private ulong activeOwner;
        private uint activeAttempt;
        private float progress;
        private float progressAt;
        private float ownerHeardAt;
        private bool holding;
        private bool awaitingRelease;
        private bool progressDue;
        private float nextProgressAt;
        private bool blockedUntilRelease;
        private bool commitSent;

        /// <summary>
        /// Starts closed. <paramref name="lastIssuedAttempt"/> carries the attempt counter
        /// over when the view is recreated, so attempt ids are not reused within a session.
        /// </summary>
        public ClientSkipView(ulong localSteamId, SkipMode mode, uint lastIssuedAttempt)
        {
            this.localSteamId = localSteamId;
            this.mode = mode;
            this.lastIssuedAttempt = lastIssuedAttempt;
        }

        public ulong LocalSteamId => localSteamId;
        public SkipMode Mode => mode;
        public uint LastIssuedAttempt => lastIssuedAttempt;
        public bool Eligible => eligible;
        public bool Committed => committed;
        public bool AwaitingGrant => awaitingGrant;
        public uint LocalAttempt => localAttempt;
        public ulong ActiveOwner => activeOwner;
        public uint ActiveAttempt => activeAttempt;
        public float Progress => progress;
        public float ProgressAt => progressAt;
        public bool Holding => holding;
        public bool AwaitingRelease => awaitingRelease;
        public bool BlockedUntilRelease => blockedUntilRelease;
        public bool CommitSent => commitSent;
        public bool IsLocalOwner => activeOwner != 0UL && activeOwner == localSteamId;
        public bool HasRemoteOwner => activeOwner != 0UL && activeOwner != localSteamId;

        /// <summary>
        /// The local input is held and nothing is in progress: issue a new attempt and
        /// ask the host. Pressing while another player holds the skip latches a block, so
        /// the press cannot turn into a request the moment that player lets go.
        /// </summary>
        public ClientSkipDecision BeginLocalAttempt(float now)
        {
            if (!eligible)
                return Refuse(SkipFault.NotEligible);
            if (committed)
                return Refuse(SkipFault.AlreadyCommitted);
            if (!PresentationSkipArbiter.IsFinite(now))
                return Refuse(SkipFault.InvalidTime);
            if (HasRemoteOwner)
            {
                blockedUntilRelease = true;
                return new ClientSkipDecision(
                    ClientSkipAction.None, SkipFault.RemoteOwnerActive, activeOwner, activeAttempt, 0f);
            }

            if (blockedUntilRelease)
                return Refuse(SkipFault.BlockedUntilRelease);
            if (awaitingGrant || IsLocalOwner)
                return Refuse(SkipFault.AttemptInProgress);

            lastIssuedAttempt = PresentationSkipArbiter.NextAttemptId(lastIssuedAttempt);
            localAttempt = lastIssuedAttempt;
            awaitingGrant = true;
            nextRequestAt = now + PresentationSkipArbiter.RequestRetryIntervalSeconds;
            return new ClientSkipDecision(ClientSkipAction.SendRequest, SkipFault.None, localSteamId, localAttempt, 0f);
        }

        /// <summary>
        /// The local input is not held. This never refuses: it lifts the block, withdraws
        /// an unanswered request, and gives a granted hold back to the host. The grant
        /// itself stays until the host's release, or until <see cref="Tick"/> gives up on it.
        /// </summary>
        public ClientSkipDecision ReleaseLocalInput()
        {
            blockedUntilRelease = false;
            if (!eligible || committed)
                return default(ClientSkipDecision);

            if (awaitingGrant)
            {
                uint withdrawn = localAttempt;
                awaitingGrant = false;
                localAttempt = 0u;
                return new ClientSkipDecision(ClientSkipAction.SendCancel, SkipFault.None, localSteamId, withdrawn, 0f);
            }

            if (IsLocalOwner && holding)
            {
                holding = false;
                awaitingRelease = true;
                progress = 0f;
                return new ClientSkipDecision(
                    ClientSkipAction.SendCancel, SkipFault.None, localSteamId, activeAttempt, 0f);
            }

            return default(ClientSkipDecision);
        }

        /// <summary>
        /// The local owner reports how far its hold has come. The first report, a
        /// completed hold and one report per broadcast interval are sent to the party.
        /// </summary>
        public ClientSkipDecision ReportLocalProgress(float value, float now)
        {
            if (!eligible)
                return Refuse(SkipFault.NotEligible);
            if (committed)
                return Refuse(SkipFault.AlreadyCommitted);
            if (!IsLocalOwner || !holding)
                return Refuse(SkipFault.NoMatchingGrant);
            if (!PresentationSkipArbiter.IsFinite(value))
                return Refuse(SkipFault.InvalidProgress);
            if (!PresentationSkipArbiter.IsFinite(now))
                return Refuse(SkipFault.InvalidTime);

            progress = PresentationSkipArbiter.Clamp01(value);
            progressAt = now;
            ownerHeardAt = now;
            if (progressDue || progress >= 1f || now >= nextProgressAt)
            {
                progressDue = false;
                nextProgressAt = now + PresentationSkipArbiter.ProgressBroadcastIntervalSeconds;
                return new ClientSkipDecision(
                    ClientSkipAction.SendProgress, SkipFault.None, localSteamId, activeAttempt, progress);
            }

            return new ClientSkipDecision(ClientSkipAction.None, SkipFault.None, localSteamId, activeAttempt, progress);
        }

        /// <summary>
        /// The local owner's hold is complete: the commit goes to the host, and nothing is
        /// skipped here. The skip happens when the host's re-broadcast arrives, so every
        /// machine, this one included, skips at the same point. Refused for anybody who is
        /// not the granted owner with a completed hold, and once per intro.
        /// </summary>
        public ClientSkipDecision CommitLocal()
        {
            if (!eligible)
                return Refuse(SkipFault.NotEligible);
            if (committed)
                return Refuse(SkipFault.AlreadyCommitted);
            if (commitSent)
                return Refuse(SkipFault.DuplicateCommit);
            if (!IsLocalOwner || !holding)
                return Refuse(SkipFault.NoMatchingGrant);
            if (progress < 1f)
                return Refuse(SkipFault.HoldIncomplete);

            commitSent = true;
            return new ClientSkipDecision(ClientSkipAction.SendCommit, SkipFault.None, localSteamId, activeAttempt, 1f);
        }

        /// <summary>
        /// The host names the owner. A grant for the local player starts its hold under
        /// the granted attempt; a grant for anybody else ends a local request and blocks
        /// the local input until it is released.
        /// </summary>
        public ClientSkipDecision OnGrant(ulong sender, ulong host, ulong owner, uint attempt, float now)
        {
            SkipFault fault = AdmitFromHost(sender, host);
            if (fault != SkipFault.None)
                return Refuse(fault);
            if (owner == 0UL)
                return Refuse(SkipFault.InvalidOwner);
            if (attempt == 0u)
                return Refuse(SkipFault.InvalidAttempt);
            if (!PresentationSkipArbiter.IsFinite(now))
                return Refuse(SkipFault.InvalidTime);

            if (activeOwner == owner && activeAttempt == attempt)
            {
                ownerHeardAt = now;
                return new ClientSkipDecision(ClientSkipAction.None, SkipFault.None, owner, attempt, progress);
            }

            bool wasHolding = holding;
            activeOwner = owner;
            activeAttempt = attempt;
            progress = 0f;
            progressAt = now;
            ownerHeardAt = now;
            awaitingGrant = false;
            awaitingRelease = false;
            if (owner == localSteamId)
            {
                localAttempt = attempt;
                holding = true;
                progressDue = true;
                nextProgressAt = now;
                return new ClientSkipDecision(ClientSkipAction.BeginHold, SkipFault.None, owner, attempt, 0f);
            }

            localAttempt = 0u;
            holding = false;
            blockedUntilRelease = true;
            return new ClientSkipDecision(
                wasHolding ? ClientSkipAction.EndHold : ClientSkipAction.None, SkipFault.None, owner, attempt, 0f);
        }

        /// <summary>The host ends a grant. Only the exact owner and attempt are released.</summary>
        public ClientSkipDecision OnRelease(ulong sender, ulong host, ulong owner, uint attempt)
        {
            SkipFault fault = AdmitFromHost(sender, host);
            if (fault != SkipFault.None)
                return Refuse(fault);
            if (owner == 0UL)
                return Refuse(SkipFault.InvalidOwner);
            if (attempt == 0u)
                return Refuse(SkipFault.InvalidAttempt);
            if (activeOwner != owner || activeAttempt != attempt)
                return Refuse(SkipFault.NoMatchingGrant);

            return new ClientSkipDecision(
                ClearActiveOwner() ? ClientSkipAction.EndHold : ClientSkipAction.None,
                SkipFault.None, owner, attempt, 0f);
        }

        /// <summary>
        /// The owner reports its hold. It is believed only from the owner itself, for the
        /// granted attempt, and never moves the shown progress backwards.
        /// </summary>
        public ClientSkipDecision OnProgress(ulong sender, ulong owner, uint attempt, float value, float now)
        {
            if (!eligible)
                return Refuse(SkipFault.NotEligible);
            if (committed)
                return Refuse(SkipFault.AlreadyCommitted);
            if (sender == 0UL || sender == localSteamId)
                return Refuse(SkipFault.InvalidSender);
            if (sender != owner)
                return Refuse(SkipFault.SenderNotOwner);
            if (activeOwner != owner || activeAttempt != attempt)
                return Refuse(SkipFault.NoMatchingGrant);
            if (!PresentationSkipArbiter.IsFinite(value))
                return Refuse(SkipFault.InvalidProgress);
            if (!PresentationSkipArbiter.IsFinite(now))
                return Refuse(SkipFault.InvalidTime);

            float clamped = PresentationSkipArbiter.Clamp01(value);
            if (clamped < progress)
                return Refuse(SkipFault.ProgressRegressed);

            progress = clamped;
            progressAt = now;
            ownerHeardAt = now;
            return new ClientSkipDecision(ClientSkipAction.None, SkipFault.None, owner, attempt, clamped);
        }

        /// <summary>
        /// The terminal skip arrives. It is applied only when it comes from the host, which
        /// sends it once it has judged a participant's commit. A frame from any other sender,
        /// including the owner, is refused and changes nothing.
        /// </summary>
        public ClientSkipDecision OnCommit(ulong sender, ulong host)
        {
            if (!eligible)
                return Refuse(SkipFault.NotEligible);
            if (committed)
                return Refuse(SkipFault.DuplicateCommit);
            if (sender == 0UL || host == 0UL)
                return Refuse(SkipFault.InvalidSender);
            if (sender != host)
                return Refuse(SkipFault.SenderNotHost);

            ClearIntroState();
            committed = true;
            return new ClientSkipDecision(ClientSkipAction.Skip, SkipFault.None, sender, 0u, 1f);
        }

        /// <summary>
        /// Repeats an unanswered request when it is due, and drops an owner this machine
        /// has heard nothing from for longer than
        /// <see cref="PresentationSkipArbiter.ClientOwnerStaleSeconds"/>: a remote owner,
        /// or the local grant after its hold was given back. A local hold in progress is
        /// never dropped here. A clock that runs backwards restarts the wait.
        /// </summary>
        public ClientSkipDecision Tick(float now)
        {
            if (!PresentationSkipArbiter.IsFinite(now))
                return Refuse(SkipFault.InvalidTime);
            if (!eligible || committed)
                return default(ClientSkipDecision);

            if (awaitingGrant)
            {
                if (now < nextRequestAt)
                    return default(ClientSkipDecision);
                nextRequestAt = now + PresentationSkipArbiter.RequestRetryIntervalSeconds;
                return new ClientSkipDecision(
                    ClientSkipAction.SendRequest, SkipFault.None, localSteamId, localAttempt, 0f);
            }

            if (activeOwner == 0UL || (IsLocalOwner && !awaitingRelease))
                return default(ClientSkipDecision);
            if (now < ownerHeardAt)
            {
                ownerHeardAt = now;
                return default(ClientSkipDecision);
            }

            if (now - ownerHeardAt <= PresentationSkipArbiter.ClientOwnerStaleSeconds)
                return default(ClientSkipDecision);

            ulong staleOwner = activeOwner;
            uint staleAttempt = activeAttempt;
            ClearActiveOwner();
            return new ClientSkipDecision(
                ClientSkipAction.ClearStaleOwner, SkipFault.None, staleOwner, staleAttempt, 0f);
        }

        /// <summary>
        /// The host is gone, and with it everybody who could grant or release. Nothing it
        /// announced is kept, so the player is not left blocked behind an owner that will
        /// never be released. A skip that already happened stays done.
        /// </summary>
        public ClientSkipDecision OnHostLost()
        {
            bool wasHolding = holding;
            ClearIntroState();
            return new ClientSkipDecision(
                wasHolding ? ClientSkipAction.EndHold : ClientSkipAction.None, SkipFault.None, 0UL, 0u, 0f);
        }

        /// <summary>
        /// Drops everything about the current intro, including a skip that happened. The
        /// attempt counter is kept.
        /// </summary>
        public ClientSkipDecision Reset(SkipResetCause cause)
        {
            bool wasHolding = holding;
            ClearIntroState();
            committed = false;
            eligible = cause == SkipResetCause.IntroStarted &&
                       PresentationSkipArbiter.IsSupported(mode) &&
                       localSteamId != 0UL;
            return new ClientSkipDecision(
                wasHolding ? ClientSkipAction.EndHold : ClientSkipAction.None, SkipFault.None, 0UL, 0u, 0f);
        }

        /// <summary>
        /// The ring to draw: the local hold as reported, or a remote owner's last report
        /// carried forward at the hold rate so the ring moves between reports.
        /// </summary>
        public float DisplayProgress(float now)
        {
            if (activeOwner == 0UL)
                return 0f;
            if (activeOwner == localSteamId || !PresentationSkipArbiter.IsFinite(now))
                return progress;

            float elapsed = now - progressAt;
            if (elapsed < 0f)
                elapsed = 0f;
            return PresentationSkipArbiter.Clamp01(progress + elapsed / PresentationSkipArbiter.HoldDurationSeconds);
        }

        private SkipFault AdmitFromHost(ulong sender, ulong host)
        {
            if (!eligible)
                return SkipFault.NotEligible;
            if (committed)
                return SkipFault.AlreadyCommitted;
            if (sender == 0UL || host == 0UL)
                return SkipFault.InvalidSender;
            return sender == host ? SkipFault.None : SkipFault.SenderNotHost;
        }

        /// <summary>Ends the current grant as a release does; true when a local hold was running.</summary>
        private bool ClearActiveOwner()
        {
            bool wasLocal = IsLocalOwner;
            bool wasHolding = holding;
            activeOwner = 0UL;
            activeAttempt = 0u;
            progress = 0f;
            progressAt = 0f;
            ownerHeardAt = 0f;
            awaitingRelease = false;
            if (wasLocal)
            {
                awaitingGrant = false;
                localAttempt = 0u;
                holding = false;
                progressDue = false;
                return wasHolding;
            }

            blockedUntilRelease = true;
            return false;
        }

        private void ClearIntroState()
        {
            awaitingGrant = false;
            localAttempt = 0u;
            nextRequestAt = 0f;
            activeOwner = 0UL;
            activeAttempt = 0u;
            progress = 0f;
            progressAt = 0f;
            ownerHeardAt = 0f;
            holding = false;
            awaitingRelease = false;
            progressDue = false;
            nextProgressAt = 0f;
            blockedUntilRelease = false;
            commitSent = false;
        }

        private static ClientSkipDecision Refuse(SkipFault fault)
        {
            return new ClientSkipDecision(ClientSkipAction.None, fault, 0UL, 0u, 0f);
        }
    }

    /// <summary>
    /// Connects a <see cref="HostSkipArbiter"/> to the shared release hub, so a
    /// departed peer's owner grant ends through <see cref="HostSkipArbiter.OnPeerLeft"/>
    /// and a session end through <see cref="HostSkipArbiter.Reset"/>. Each release the
    /// arbiter decides is handed to <c>onRelease</c>, which tells the peers and ends the
    /// grant on this machine.
    /// </summary>
    /// <remarks>
    /// The intro skip handler creates the arbiter and registers this adapter with the
    /// hub when the handler starts, and unregisters it when the handler is destroyed.
    /// The arbiter keeps only a Steam ID for its owner, not an admission, so a stale
    /// sweep takes nothing here: the owner ends on its departure by Steam ID, on a
    /// session end, or when <see cref="HostSkipArbiter.Tick"/> finds it silent.
    /// </remarks>
    public sealed class HostSkipArbiterPeerRecords : IPeerSessionRecords
    {
        private readonly HostSkipArbiter arbiter;
        private readonly Action<HostSkipDecision, PeerRecordReleaseReason> onRelease;

        public HostSkipArbiterPeerRecords(HostSkipArbiter arbiter, Action<HostSkipDecision> onRelease)
            : this(arbiter, onRelease == null ? (Action<HostSkipDecision, PeerRecordReleaseReason>)null
                : (decision, reason) => onRelease(decision))
        {
        }

        /// <summary>
        /// The release callback also names the reason the hub gave: a departure of the owner is
        /// <see cref="PeerRecordReleaseReason.PeerLeft"/>, and a session end is the hub's session reason.
        /// </summary>
        public HostSkipArbiterPeerRecords(HostSkipArbiter arbiter, Action<HostSkipDecision, PeerRecordReleaseReason> onRelease)
        {
            this.arbiter = arbiter ?? throw new ArgumentNullException(nameof(arbiter));
            this.onRelease = onRelease;
        }

        public int ReleasePeer(ulong steamId, PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            if (steamId == 0UL || arbiter.OwnerSteamId != steamId)
                return 0;
            return Announce(arbiter.OnPeerLeft(steamId), reason);
        }

        public int ReleaseAll(PeerRecordReleaseReason reason)
        {
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            return Announce(arbiter.Reset(SkipResetCause.SessionEnded), reason);
        }

        public int ReleaseStale(
            Func<PeerSessionKey, bool> isCurrent,
            PeerRecordReleaseReason reason)
        {
            if (isCurrent == null)
                throw new ArgumentNullException(nameof(isCurrent));
            PeerRecordReleaseReasons.Require(reason, nameof(reason));
            return 0;
        }

        private int Announce(HostSkipDecision decision, PeerRecordReleaseReason reason)
        {
            if (decision.Action != HostSkipAction.Release)
                return 0;
            onRelease?.Invoke(decision, reason);
            return 1;
        }
    }
}
