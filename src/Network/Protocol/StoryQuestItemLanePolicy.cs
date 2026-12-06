using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// What a receiver must have established about the sender of a story-item frame before it acts on the
    /// kind, beyond the session and the direction. The receive order applies these; the sender half is a
    /// pure function of facts the transport resolves, so it is tested apart from the transport.
    /// </summary>
    internal enum StoryQuestItemAdmission : byte
    {
        /// <summary>Refused: the kind is not one this revision reads.</summary>
        Refused = 0,

        /// <summary>
        /// The sender is a current, compatibility-validated member of the lobby other than the host,
        /// speaking for itself: the frame's actor is the authenticated sender.
        /// </summary>
        AdmittedMemberForItself = 1,

        /// <summary>The sender is the exact lobby owner and the session's host.</summary>
        HostToMember = 2
    }

    /// <summary>
    /// What the receiver decided about one decoded story-item frame. One reason per refusal, in the order
    /// the checks run; the transport acts on the verdict and decides nothing itself.
    /// </summary>
    internal enum StoryQuestItemReceive : byte
    {
        /// <summary>The frame may be acted on: its sender may send this kind to this receiver and stands behind it.</summary>
        Accepted = 0,

        /// <summary>The kind has no row, or its row does not let this sender role reach this receiver role.</summary>
        DirectionRefused = 1,

        /// <summary>The frame names another lobby, host or session epoch than the session the receiver is bound to.</summary>
        WrongSession = 2,

        /// <summary>The sender is not a current, validated member of this lobby in the bound session.</summary>
        SenderNotCurrent = 3,

        /// <summary>A report whose actor is not its authenticated sender, or whose sender is the host.</summary>
        NotItsOwnReport = 4,

        /// <summary>A report from a member that is not a current participant of the world.</summary>
        SenderNotInWorld = 5
    }

    /// <summary>One reviewed row of the story-item lane: who may send an inner kind, and what the receiver must establish.</summary>
    internal sealed class StoryQuestItemKindRow
    {
        internal StoryQuestItemKindRow(StoryQuestItemMessageKind kind, OpDirection direction, StoryQuestItemAdmission admission)
        {
            Kind = kind;
            Direction = direction;
            Admission = admission;
        }

        internal StoryQuestItemMessageKind Kind { get; }
        internal OpDirection Direction { get; }
        internal StoryQuestItemAdmission Admission { get; }
    }

    /// <summary>
    /// The per-kind policy of the story-item lane (opcode 133): one reviewed row for each inner kind. The
    /// funnel's own rows say that the opcode is bidirectional, carries campaign state a member may only
    /// request, is metered per sender, session-bound and world-generation-scoped; each kind's row refines
    /// the direction to one role and names the admission the receiver applies. A kind without a row is
    /// refused, so adding one without review is a failing test and a refused frame, never an implicit rule.
    /// The rate is the opcode's own bucket in <see cref="OperationRatePolicy"/>; this lane keeps no
    /// per-sender window of its own.
    /// </summary>
    internal static class StoryQuestItemLanePolicy
    {
        private static readonly StoryQuestItemKindRow[] Rows =
        {
            new StoryQuestItemKindRow(StoryQuestItemMessageKind.Report, OpDirection.ClientToHost,
                StoryQuestItemAdmission.AdmittedMemberForItself),
            new StoryQuestItemKindRow(StoryQuestItemMessageKind.Set, OpDirection.HostToClient,
                StoryQuestItemAdmission.HostToMember)
        };

        internal static int KindCount => Rows.Length;

        internal static bool TryGetRow(StoryQuestItemMessageKind kind, out StoryQuestItemKindRow row)
        {
            for (int i = 0; i < Rows.Length; i++)
            {
                if (Rows[i].Kind != kind) continue;
                row = Rows[i];
                return true;
            }
            row = null;
            return false;
        }

        /// <summary>True when the kind has a row and the funnel's role matrix lets this sender role send it to this receiver role.</summary>
        internal static bool IsAllowed(StoryQuestItemMessageKind kind, bool localIsHost, bool senderIsHost) =>
            TryGetRow(kind, out StoryQuestItemKindRow row) && row.Admission != StoryQuestItemAdmission.Refused &&
            OpcodeDirectionPolicy.IsAllowed(row.Direction, localIsHost, senderIsHost);

        /// <summary>
        /// The receive decision of the lane once the payload has decoded: who may send which kind, to whom,
        /// in which session, as a pure function of the roles, the identities and two facts the transport
        /// resolves from the lobby. A client accepts a record frame only from the session's host, inside
        /// the session the frame names; the host accepts a report only from a member that is its own actor
        /// and a current participant of the world, never from the host and never on a client. The sender
        /// is the host when its Steam ID is the session's host ID, decided here from the raw identities
        /// and not from a flag the caller derived.
        /// </summary>
        /// <param name="message">The decoded frame; its kind is the claim being judged.</param>
        /// <param name="localIsHost">This peer's role in the bound session.</param>
        /// <param name="senderSteamId">The authenticated sender of the frame.</param>
        /// <param name="lobbyId">The bound session's lobby.</param>
        /// <param name="hostSteamId">The bound session's host.</param>
        /// <param name="sessionEpoch">The bound session's epoch.</param>
        /// <param name="senderIsCurrentMember">
        /// The sender is a current, compatibility-validated member of the bound lobby, in the bound session.
        /// </param>
        /// <param name="senderIsCurrentWorldParticipant">
        /// The sender is a current participant of the world; read only for a report.
        /// </param>
        internal static StoryQuestItemReceive Admit(StoryQuestItemMessage message, bool localIsHost,
            ulong senderSteamId, ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
            bool senderIsCurrentMember, bool senderIsCurrentWorldParticipant)
        {
            bool senderIsHost = senderSteamId != 0UL && senderSteamId == hostSteamId;
            if (message == null || !TryGetRow(message.Kind, out StoryQuestItemKindRow row) ||
                !IsAllowed(message.Kind, localIsHost, senderIsHost))
                return StoryQuestItemReceive.DirectionRefused;
            if (lobbyId == 0UL || hostSteamId == 0UL || sessionEpoch == 0UL ||
                !message.MatchesSession(lobbyId, hostSteamId, sessionEpoch))
                return StoryQuestItemReceive.WrongSession;
            if (!senderIsCurrentMember)
                return StoryQuestItemReceive.SenderNotCurrent;
            switch (row.Admission)
            {
                case StoryQuestItemAdmission.AdmittedMemberForItself:
                    if (senderIsHost || message.ActorSteamId != senderSteamId)
                        return StoryQuestItemReceive.NotItsOwnReport;
                    return senderIsCurrentWorldParticipant
                        ? StoryQuestItemReceive.Accepted
                        : StoryQuestItemReceive.SenderNotInWorld;
                case StoryQuestItemAdmission.HostToMember:
                    return senderIsHost && !localIsHost
                        ? StoryQuestItemReceive.Accepted
                        : StoryQuestItemReceive.DirectionRefused;
                default:
                    return StoryQuestItemReceive.DirectionRefused;
            }
        }
    }
}
