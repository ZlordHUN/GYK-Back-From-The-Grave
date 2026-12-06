namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The one answer the application dispatch gate gives for one frame: it may
    /// reach a handler, or the first reason it may not.
    ///
    /// The receive funnel used to make this decision inline, as two bool helpers
    /// that each logged their own refusal, so "why was this frame dropped" was only
    /// visible as log text and the complete authorization matrix (opcode by local
    /// role by sender role by membership by release by session liveness by lobby
    /// currency) could not be executed without Steam. This enum names every exit
    /// of that decision, and the funnel now logs a refusal by it, so the matrix is
    /// one table that can be enumerated, reviewed and pinned.
    ///
    /// The values are ordered by the position of the check that produces them, and
    /// the refused value is zero, so an uninitialised verdict can never read as
    /// permission.
    /// </summary>
    public enum ApplicationAdmissionVerdict : byte
    {
        /// <summary>
        /// No verdict was reached. The gate never produces it and nothing admits
        /// it; it exists so the default value is a refusal.
        /// </summary>
        None = 0,

        /// <summary>
        /// Every check this gate owns passed. That is not evidence that the
        /// handler applied anything: payload, actor and field authority are still
        /// the receiving subsystem's to prove.
        /// </summary>
        Admit = 1,

        /// <summary>
        /// The sender's session was released (it left, or it was declared lost)
        /// and it has not rejoined. Checked before anything else, so it covers
        /// legacy save frames too.
        /// </summary>
        DropReleasedPeer = 2,

        /// <summary>
        /// The judged opcode is not dispatched in this revision, or the sender's
        /// lobby role may not send it to this peer's lobby role.
        /// </summary>
        DropDirection = 3,

        /// <summary>
        /// The opcode has a direction but declares no owner or authority for the
        /// state it carries.
        /// </summary>
        DropUnclassifiedOwnership = 4,

        /// <summary>
        /// The opcode's declared authority cannot be exercised through its
        /// declared direction: the two policy tables contradict each other.
        /// </summary>
        DropUnreachableOwnership = 5,

        /// <summary>
        /// The first byte has no session requirement: an undefined value, a
        /// reserved framing byte or a retired opcode.
        /// </summary>
        DropUndispatched = 6,

        /// <summary>
        /// The opcode is session-bound and this peer's transport has no live
        /// session (no lobby or no local nonce).
        /// </summary>
        DropNoLiveSession = 7,

        /// <summary>
        /// The opcode is session-bound and this peer's transport session is live
        /// but bound to a lobby this peer is no longer in.
        /// </summary>
        DropStaleLobby = 8
    }

    /// <summary>
    /// The facts the application dispatch gate reads about this peer and the
    /// sender, captured once so one decision cannot mix two lobby states.
    ///
    /// Every field is the answer to one query the funnel makes, named so the
    /// source of truth is unambiguous: roles come from the exact current lobby
    /// owner, never from an advertised or cached hint, and session facts describe
    /// this peer's own transport, not anything the frame claims about itself.
    ///
    /// The default value describes a peer that is in no lobby and has no session.
    /// That is a real state, and the gate answers it exactly as the funnel does:
    /// only bootstrap opcodes pass, and a frame with no opcode is left to the
    /// legacy string lane's own policy.
    /// </summary>
    public readonly struct ApplicationAdmissionContext
    {
        public ApplicationAdmissionContext(
            bool localInLobby,
            bool senderIsCurrentMember,
            bool localIsHost,
            bool senderIsExactOwner,
            bool senderReleased,
            bool transportSessionLive,
            bool transportLobbyIsCurrent)
        {
            LocalInLobby = localInLobby;
            SenderIsCurrentMember = senderIsCurrentMember;
            LocalIsHost = localIsHost;
            SenderIsExactOwner = senderIsExactOwner;
            SenderReleased = senderReleased;
            TransportSessionLive = transportSessionLive;
            TransportLobbyIsCurrent = transportLobbyIsCurrent;
        }

        /// <summary>This peer is in a lobby right now.</summary>
        public bool LocalInLobby { get; }

        /// <summary>The sender is listed in the lobby this peer is in.</summary>
        public bool SenderIsCurrentMember { get; }

        /// <summary>This peer is the host of the lobby it is in.</summary>
        public bool LocalIsHost { get; }

        /// <summary>The sender is the exact current owner of that lobby.</summary>
        public bool SenderIsExactOwner { get; }

        /// <summary>
        /// The sender's session was released during this membership and it has
        /// not re-entered the lobby since.
        /// </summary>
        public bool SenderReleased { get; }

        /// <summary>This peer's transport has a lobby and a local nonce.</summary>
        public bool TransportSessionLive { get; }

        /// <summary>
        /// The lobby this peer's transport session is bound to is the lobby this
        /// peer is in. Only meaningful beside a live session; the gate ignores it
        /// otherwise, so a stale flag cannot stand in for a missing session.
        /// </summary>
        public bool TransportLobbyIsCurrent { get; }
    }

    /// <summary>
    /// The application dispatch gate as one pure decision: released-peer
    /// quarantine, then declared direction and ownership, then the session
    /// requirement, in the order the receive funnel used to check them inline.
    ///
    /// It exists because that order is the authorization rule. Which check runs
    /// first decides what a hostile or stale frame is refused for, and a refusal
    /// that moves behind a different check can silently become an admission for
    /// the frames only the earlier check caught. Stated as a function of plain
    /// facts, the whole matrix is executable for a host and any number of
    /// members without a Steam lobby.
    ///
    /// The funnel calls it: <c>SteamP2PManager.DispatchApplicationMessage</c> reads
    /// the facts once and asks <see cref="Evaluate"/>, and the lobby lane asks
    /// <see cref="EvaluateSession"/>. It deliberately does not judge what the
    /// funnel settles elsewhere: frame bounds, the world-generation
    /// envelope that is opened before these checks and judged again after them,
    /// the ingress rule that only lobby members and the pre-lobby allowlist reach
    /// the funnel at all, and everything a handler must still prove about the
    /// payload. It keeps no state, reads no clock and performs no logging.
    /// </summary>
    public static class ApplicationAdmissionGate
    {
        /// <summary>
        /// The verdict for one frame that already left the world-generation
        /// envelope. <paramref name="firstByte"/> is the first byte of that
        /// unwrapped frame; <paramref name="isBinaryMessage"/> and
        /// <paramref name="isLegacySaveFrame"/> are the wire discriminator's two
        /// answers for the same bytes.
        /// </summary>
        public static ApplicationAdmissionVerdict Evaluate(
            byte firstByte,
            bool isBinaryMessage,
            bool isLegacySaveFrame,
            ApplicationAdmissionContext context)
        {
            // Quarantine comes first and is not limited to opcodes: a peer that
            // was released but is still listed by Steam must not resume its
            // session through the legacy save lane either.
            if (context.SenderReleased)
                return ApplicationAdmissionVerdict.DropReleasedPeer;

            // Only an explicit legacy save frame skips the role check, because
            // that lane has its own sender and request authorization. A frame
            // that is not a binary message has no opcode, so it is judged as the
            // unassigned value zero and can never borrow a real opcode's
            // direction by its leading byte.
            if (!isLegacySaveFrame)
            {
                Op dispatchOp = isBinaryMessage ? (Op)firstByte : (Op)0;
                ApplicationAdmissionVerdict role =
                    EvaluateDirectionAndOwnership(dispatchOp, context);
                if (role != ApplicationAdmissionVerdict.Admit)
                    return role;
            }

            // The session requirement is an opcode table, so it judges binary
            // messages only. Gating the save lane here as well would double-gate
            // a lane that is authorized separately.
            if (isBinaryMessage)
            {
                ApplicationAdmissionVerdict session =
                    EvaluateSession(firstByte, context);
                if (session != ApplicationAdmissionVerdict.Admit)
                    return session;
            }

            return ApplicationAdmissionVerdict.Admit;
        }

        /// <summary>
        /// The declared-direction and declared-ownership stage for one judged
        /// opcode. <c>Admit</c> here means only that this stage does not refuse.
        ///
        /// Traffic is not judged at all while this peer is in no lobby or the
        /// sender is not a current member: there is no role to compare, and that
        /// traffic was already limited to the pre-lobby allowlist before it
        /// reached the funnel. This stage is therefore not a membership check.
        /// </summary>
        public static ApplicationAdmissionVerdict EvaluateDirectionAndOwnership(
            Op op,
            ApplicationAdmissionContext context)
        {
            if (!context.LocalInLobby || !context.SenderIsCurrentMember)
                return ApplicationAdmissionVerdict.Admit;

            bool directionAllowed =
                OpcodeDirectionPolicy.TryGetDirection(op, out OpDirection direction) &&
                OpcodeDirectionPolicy.IsAllowed(
                    direction, context.LocalIsHost, context.SenderIsExactOwner);
            return JudgeDeclarations(
                directionAllowed,
                OpcodeOwnershipPolicy.IsClassified(op),
                OpcodeOwnershipPolicy.IsReachable(op));
        }

        /// <summary>
        /// The pure rule behind <see cref="EvaluateDirectionAndOwnership"/>,
        /// extracted so the ownership refusals are testable without fabricating
        /// an opcode table entry: the shipped tables contain no unclassified and
        /// no unreachable opcode, so those two verdicts cannot be reached through
        /// a real opcode. Direction is judged first; ownership is only consulted
        /// for an opcode whose direction was accepted.
        /// </summary>
        public static ApplicationAdmissionVerdict JudgeDeclarations(
            bool directionAllowed,
            bool ownershipClassified,
            bool ownershipReachable)
        {
            if (!directionAllowed)
                return ApplicationAdmissionVerdict.DropDirection;
            if (!ownershipClassified)
                return ApplicationAdmissionVerdict.DropUnclassifiedOwnership;
            if (!ownershipReachable)
                return ApplicationAdmissionVerdict.DropUnreachableOwnership;
            return ApplicationAdmissionVerdict.Admit;
        }

        /// <summary>
        /// The session-requirement stage for one opcode byte. <c>Admit</c> here
        /// means only that this stage does not refuse. It is self-contained
        /// (including the released-peer check) because the lobby lane consults it
        /// on its own, outside the binary funnel.
        /// </summary>
        public static ApplicationAdmissionVerdict EvaluateSession(
            byte opcode,
            ApplicationAdmissionContext context)
        {
            bool dispatched = SessionAdmissionPolicy.TryGetRequirement(
                (Op)opcode, out SessionRequirement requirement);
            return JudgeSession(
                dispatched,
                requirement,
                context.SenderReleased,
                context.TransportSessionLive,
                context.TransportLobbyIsCurrent);
        }

        /// <summary>
        /// The pure rule behind <see cref="EvaluateSession"/>. The lookup result
        /// and the requirement are both taken, and each refuses on its own, so a
        /// caller that only carried one of them forward still cannot admit a
        /// value this revision does not dispatch.
        ///
        /// Lobby currency is only read beside a live session. A session-bound
        /// frame refused with no live session is reported as that, never as a
        /// stale lobby, so the two halves stay separately diagnosable.
        /// </summary>
        public static ApplicationAdmissionVerdict JudgeSession(
            bool dispatched,
            SessionRequirement requirement,
            bool senderReleased,
            bool transportSessionLive,
            bool transportLobbyIsCurrent)
        {
            if (!dispatched)
                return ApplicationAdmissionVerdict.DropUndispatched;
            if (senderReleased)
                return ApplicationAdmissionVerdict.DropReleasedPeer;

            bool lobbyIsCurrent = transportSessionLive && transportLobbyIsCurrent;
            if (SessionAdmissionPolicy.IsAdmitted(
                    requirement, transportSessionLive, lobbyIsCurrent))
            {
                return ApplicationAdmissionVerdict.Admit;
            }

            // Only a session-bound requirement is refused for session state. Any
            // other refused requirement is one the table does not declare, so it
            // is reported as not dispatched rather than blamed on the session.
            if (requirement != SessionRequirement.BoundSession)
                return ApplicationAdmissionVerdict.DropUndispatched;

            return transportSessionLive
                ? ApplicationAdmissionVerdict.DropStaleLobby
                : ApplicationAdmissionVerdict.DropNoLiveSession;
        }

        /// <summary>
        /// True only for <c>Admit</c>. Every other value, including the default
        /// and any value this revision does not define, is a refusal.
        /// </summary>
        public static bool IsAdmitted(ApplicationAdmissionVerdict verdict)
        {
            return verdict == ApplicationAdmissionVerdict.Admit;
        }

        /// <summary>
        /// One stable reason per verdict, so a refusal can be reported without a
        /// packet capture and without each caller wording it differently.
        /// </summary>
        public static string Describe(ApplicationAdmissionVerdict verdict)
        {
            switch (verdict)
            {
                case ApplicationAdmissionVerdict.Admit:
                    return "admitted";
                case ApplicationAdmissionVerdict.DropReleasedPeer:
                    return "the sender's session was released and it must rejoin";
                case ApplicationAdmissionVerdict.DropDirection:
                    return "the opcode is not dispatched or the sender's role may not send it here";
                case ApplicationAdmissionVerdict.DropUnclassifiedOwnership:
                    return "the opcode has no declared ownership or authority";
                case ApplicationAdmissionVerdict.DropUnreachableOwnership:
                    return "the opcode cannot exercise its declared ownership under its declared direction";
                case ApplicationAdmissionVerdict.DropUndispatched:
                    return "the value is not a dispatched application opcode in this revision";
                case ApplicationAdmissionVerdict.DropNoLiveSession:
                    return "this peer has no live transport session";
                case ApplicationAdmissionVerdict.DropStaleLobby:
                    return "this peer's transport session is bound to a lobby it is no longer in";
                default:
                    return "no verdict";
            }
        }
    }
}
