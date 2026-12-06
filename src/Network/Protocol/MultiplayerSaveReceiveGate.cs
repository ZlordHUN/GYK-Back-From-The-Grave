using System;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// The answer of <see cref="MultiplayerSaveReceiveGate.TryAdmit"/>: the frame is routed to the
    /// kind's state, or the first reason it is not.
    /// </summary>
    internal enum MultiplayerSaveReceiveVerdict : byte
    {
        /// <summary>Every check passed; the decoded frame is untrusted content for the kind's state (collector, ledger, round).</summary>
        Routed = 1,

        /// <summary>Not a frame of the lane: wrong opcode or schema, unknown kind, a bad session tuple, or not the exact length its kind implies.</summary>
        Malformed,

        /// <summary>This peer has no session to judge against, or the sender is not a real identity.</summary>
        NoSession,

        /// <summary>The frame names another lobby, host, session epoch or world generation than this peer's.</summary>
        SessionMismatch,

        /// <summary>The kind is reserved (the legacy import).</summary>
        Reserved,

        /// <summary>This peer's role does not read the kind.</summary>
        WrongDirection,

        /// <summary>A host kind from someone who is not the session's host and exact lobby owner, or a member kind that claims to come from the host.</summary>
        WrongHost,

        /// <summary>A member kind from a peer that is not a current, compatibility-validated member.</summary>
        NotAdmitted,

        /// <summary>The sender is over its frame budget for the kind.</summary>
        OverBudget,

        /// <summary>The full decode refused the frame, or read another kind or session than the peek did.</summary>
        DecodeFailed,

        /// <summary>An ask that names another member than this peer.</summary>
        NotAddressed
    }

    /// <summary>
    /// What a receiver knows about its own side of one frame: the session it is in (lobby, host,
    /// session epoch and the active world generation), whether it is the host, who it is, and two
    /// questions about the sender that only the lobby can answer. The questions are asked at most
    /// once per frame and a throwing answer counts as no.
    /// </summary>
    internal sealed class MultiplayerSaveReceiveContext
    {
        internal MultiplayerSaveReceiveContext(MultiplayerSaveSession session, bool localIsHost,
            ulong localActorSteamId, Func<ulong, bool> isExactLobbyOwner,
            Func<ulong, bool> isAdmittedMember)
        {
            Session = session;
            LocalIsHost = localIsHost;
            LocalActorSteamId = localActorSteamId;
            IsExactLobbyOwner = isExactLobbyOwner;
            IsAdmittedMember = isAdmittedMember;
        }

        internal MultiplayerSaveSession Session { get; }
        internal bool LocalIsHost { get; }
        internal ulong LocalActorSteamId { get; }

        /// <summary>Whether the peer is the exact current owner of the lobby this peer is in.</summary>
        internal Func<ulong, bool> IsExactLobbyOwner { get; }

        /// <summary>Whether the peer is a current lobby member that passed the compatibility check.</summary>
        internal Func<ulong, bool> IsAdmittedMember { get; }

        /// <summary>
        /// A lobby question that costs one lookup per peer: the first answer about a peer is kept, so a
        /// caller that asks before the gate does (to decide whether to build anything at all) and the
        /// gate itself share it. The context is made for one frame, so an answer never outlives the
        /// frame it was read in. A question that throws is not remembered.
        /// </summary>
        internal static Func<ulong, bool> AskedOnce(Func<ulong, bool> question)
        {
            if (question == null) return null;
            bool asked = false;
            ulong peer = 0UL;
            bool answer = false;
            return id =>
            {
                if (asked && peer == id) return answer;
                bool fresh = question(id);
                asked = true;
                peer = id;
                answer = fresh;
                return fresh;
            };
        }
    }

    /// <summary>
    /// The receive order of the multiplayer save lane as one pure function, cheapest refusal first:
    /// the header peek (opcode, schema, kind, session tuple, exact length), the session against this
    /// peer's own, the kind's reserved state and direction and the sender's role and admission, the
    /// sender's frame budget, and only then the full decode. A frame refused before the budget costs
    /// no budget, so a peer that is not a member cannot make the table grow; a frame that passes
    /// every check is still untrusted content that the kind's state judges (the collector, the
    /// ledger, the round). The transport has already checked the world-generation envelope.
    /// </summary>
    internal static class MultiplayerSaveReceiveGate
    {
        /// <summary>
        /// The header peek alone, for a caller that must know which kind a frame names, and for
        /// which session, before it builds the state that judges the frame (the host's lazy
        /// binding). It reads only the header; the admission itself is <see cref="TryAdmit"/>, and
        /// this gate stays the one place that reads the lane before admission.
        /// </summary>
        internal static bool TryPeekKind(byte[] data, int length, out MultiplayerSaveMessageKind kind,
            out MultiplayerSaveSession session)
            => MultiplayerSaveMessageCodec.TryPeekHeader(data, length, out kind, out session, out _);

        /// <summary>
        /// The sender half of <see cref="TryAdmit"/> with no budget charge and no decode: true only when
        /// the header names this session and the lane's sender judgment admits the frame's sender for its
        /// kind. A switched-off host asks it before a frame may cancel an open round, so a frame from a
        /// sender the lane would refuse changes no round and no hold.
        /// </summary>
        internal static bool IsLaneAdmittedSender(ulong senderSteamId, byte[] data, int length,
            MultiplayerSaveReceiveContext context)
        {
            if (data == null || context == null || context.Session == null || senderSteamId == 0UL ||
                context.LocalActorSteamId == 0UL)
                return false;
            if (!TryPeekKind(data, length, out MultiplayerSaveMessageKind kind, out MultiplayerSaveSession named) ||
                !context.Session.Equals(named))
                return false;
            if (!MultiplayerSaveLanePolicy.TryGetRow(kind, out MultiplayerSaveKindRow row) || row.IsReserved)
                return false;
            bool exactOwner = Holds(context.IsExactLobbyOwner, senderSteamId);
            bool admitted = row.Direction == OpDirection.ClientToHost &&
                Holds(context.IsAdmittedMember, senderSteamId);
            return MultiplayerSaveLanePolicy.JudgeSender(kind, context.Session, context.LocalIsHost,
                    senderSteamId, exactOwner, admitted) == MultiplayerSaveSenderVerdict.Allowed;
        }

        /// <summary>
        /// Reads a save request the host drops before admission (no save runtime for the session, a
        /// retired runtime, a member over its frame budget), only so the host can answer it with a
        /// refusal (slice NP4b). The sender must be an admitted member of this session other than the
        /// host, and the frame a save request of this session; the caller limits how often it answers
        /// before it asks. This gate stays the one place that reads the lane before admission.
        /// </summary>
        internal static bool TryReadDroppedSaveRequest(ulong senderSteamId, byte[] data, int length,
            MultiplayerSaveReceiveContext context, out MultiplayerSaveMessageCodec.Frame request)
        {
            request = null;
            if (context == null || context.Session == null || !context.LocalIsHost || senderSteamId == 0UL ||
                senderSteamId == context.LocalActorSteamId || senderSteamId == context.Session.HostSteamId)
                return false;
            if (!MultiplayerSaveMessageCodec.TryPeekHeader(data, length,
                    out MultiplayerSaveMessageKind kind, out MultiplayerSaveSession named, out _) ||
                kind != MultiplayerSaveMessageKind.SaveRequest || !context.Session.Equals(named) ||
                !Holds(context.IsAdmittedMember, senderSteamId))
                return false;
            if (!MultiplayerSaveMessageCodec.TryDecode(data, length,
                    out MultiplayerSaveMessageCodec.Frame decoded, out _) || decoded == null ||
                decoded.Kind != kind || !decoded.Session.Equals(named))
                return false;
            request = decoded;
            return true;
        }

        internal static MultiplayerSaveReceiveVerdict TryAdmit(ulong senderSteamId, byte[] data,
            int length, MultiplayerSaveReceiveContext context, MultiplayerSaveFrameBudget budget,
            long nowMilliseconds, out MultiplayerSaveMessageCodec.Frame frame)
        {
            frame = null;
            if (context == null || context.Session == null || budget == null || senderSteamId == 0UL ||
                context.LocalActorSteamId == 0UL)
                return MultiplayerSaveReceiveVerdict.NoSession;

            if (!MultiplayerSaveMessageCodec.TryPeekHeader(data, length,
                    out MultiplayerSaveMessageKind kind, out MultiplayerSaveSession named, out _))
                return MultiplayerSaveReceiveVerdict.Malformed;
            if (!context.Session.Equals(named)) return MultiplayerSaveReceiveVerdict.SessionMismatch;

            // The lobby is asked only for a frame the cheaper checks let through: a reserved kind or
            // one this role does not read costs no lookup, and the member question is asked only
            // for a kind a member authors.
            if (!MultiplayerSaveLanePolicy.TryGetRow(kind, out MultiplayerSaveKindRow row) || row.IsReserved)
                return MultiplayerSaveReceiveVerdict.Reserved;
            if (!MultiplayerSaveLanePolicy.IsReadBy(kind, context.LocalIsHost))
                return MultiplayerSaveReceiveVerdict.WrongDirection;
            bool exactOwner = Holds(context.IsExactLobbyOwner, senderSteamId);
            bool admitted = row.Direction == OpDirection.ClientToHost &&
                Holds(context.IsAdmittedMember, senderSteamId);
            switch (MultiplayerSaveLanePolicy.JudgeSender(kind, context.Session, context.LocalIsHost,
                        senderSteamId, exactOwner, admitted))
            {
                case MultiplayerSaveSenderVerdict.Allowed: break;
                case MultiplayerSaveSenderVerdict.Reserved: return MultiplayerSaveReceiveVerdict.Reserved;
                case MultiplayerSaveSenderVerdict.WrongDirection: return MultiplayerSaveReceiveVerdict.WrongDirection;
                case MultiplayerSaveSenderVerdict.WrongHost: return MultiplayerSaveReceiveVerdict.WrongHost;
                case MultiplayerSaveSenderVerdict.NotAdmitted: return MultiplayerSaveReceiveVerdict.NotAdmitted;
                default: return MultiplayerSaveReceiveVerdict.NoSession;
            }

            if (!budget.TryCharge(senderSteamId, kind, nowMilliseconds))
                return MultiplayerSaveReceiveVerdict.OverBudget;

            if (!MultiplayerSaveMessageCodec.TryDecode(data, length,
                    out MultiplayerSaveMessageCodec.Frame decoded, out _) || decoded == null ||
                decoded.Kind != kind || !decoded.Session.Equals(named))
                return MultiplayerSaveReceiveVerdict.DecodeFailed;

            if (kind == MultiplayerSaveMessageKind.Ask && decoded.MemberSteamId != context.LocalActorSteamId)
                return MultiplayerSaveReceiveVerdict.NotAddressed;

            frame = decoded;
            return MultiplayerSaveReceiveVerdict.Routed;
        }

        private static bool Holds(Func<ulong, bool> question, ulong steamId)
        {
            try { return question != null && question(steamId); }
            catch (Exception) { return false; }
        }
    }
}
