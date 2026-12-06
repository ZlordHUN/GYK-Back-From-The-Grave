using System;
using System.Collections.Generic;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// What a frame of one inner kind may change on the side that reads it. The funnel's
    /// own opcode row says only that opcode 132 applies no state by itself; this is the
    /// finer, per-kind answer.
    /// </summary>
    internal enum MultiplayerSaveOwnership : byte
    {
        None = 0,

        /// <summary>
        /// Round bookkeeping the host authors: the receiving member freezes for it, answers it or
        /// thaws. It changes nothing but the receiver's own round state.
        /// </summary>
        HostRound = 1,

        /// <summary>
        /// The sender's own character body, offered to the open round. The funnel applies none of
        /// it: the host frames it, and its typed admission checks it is the sender's own
        /// character before anything is published.
        /// </summary>
        SenderOwnBody = 2,

        /// <summary>The sender's own save request, or the host's answer to exactly that request.</summary>
        SenderOwnRequest = 3,

        /// <summary>The legacy-slot import (L5). Reserved: nothing is read yet.</summary>
        LegacyClaim = 4
    }

    /// <summary>
    /// What a receiver must have established about the sender and the frame before it acts on
    /// a kind, beyond the session and the direction. These are the rules the receive order
    /// applies; <see cref="MultiplayerSaveLanePolicy.JudgeSender"/> and
    /// <see cref="MultiplayerSaveLanePolicy.JudgeUploadSender"/> execute the sender half.
    /// </summary>
    internal enum MultiplayerSaveAdmission : byte
    {
        /// <summary>Refused: the kind is reserved.</summary>
        Refused = 0,

        /// <summary>
        /// The sender is the exact lobby owner and the session's host, and the frame addresses the
        /// receiving member (the asked member, the requester, or everyone).
        /// </summary>
        HostToAddressedMember = 1,

        /// <summary>
        /// The sender is a current, compatibility-validated member other than the host, speaking
        /// for itself, and the open round asked it. For an upload the record's owner must be the
        /// authenticated sender and be on the round's roster.
        /// </summary>
        AskedMemberForItself = 2,

        /// <summary>
        /// The sender is a current, compatibility-validated member other than the host, speaking
        /// for itself. Whether it may save is the coordinator's answer, not this lane's.
        /// </summary>
        AdmittedMemberForItself = 3
    }

    /// <summary>
    /// One reviewed row of the lane's per-kind policy: direction, ownership, rate, admission
    /// and world scope. The opcode's rows in the funnel's tables say that opcode 132 is
    /// bidirectional, applies no state, is unmetered, session-bound and world-generation
    /// scoped; each kind's row refines the first four and inherits the last.
    /// </summary>
    internal sealed class MultiplayerSaveKindRow
    {
        internal MultiplayerSaveKindRow(MultiplayerSaveMessageKind kind, OpDirection direction,
            OpDirection plannedDirection, MultiplayerSaveOwnership ownership,
            MultiplayerSaveAdmission admission, int maximumFramesPerWindow,
            long windowMilliseconds)
        {
            Kind = kind;
            Direction = direction;
            PlannedDirection = plannedDirection;
            Ownership = ownership;
            Admission = admission;
            MaximumFramesPerWindow = maximumFramesPerWindow;
            WindowMilliseconds = windowMilliseconds;
        }

        internal MultiplayerSaveMessageKind Kind { get; }

        /// <summary>
        /// Who may send the kind to whom, in the funnel's own vocabulary:
        /// <see cref="OpDirection.HostToClient"/>, <see cref="OpDirection.ClientToHost"/>, or
        /// <see cref="OpDirection.None"/> for a reserved kind that nobody may send or read.
        /// </summary>
        internal OpDirection Direction { get; }

        /// <summary>The direction the kind will have once it is no longer reserved.</summary>
        internal OpDirection PlannedDirection { get; }

        internal MultiplayerSaveOwnership Ownership { get; }
        internal MultiplayerSaveAdmission Admission { get; }

        /// <summary>Frames one authenticated sender may send of this kind in one window; zero for a reserved kind.</summary>
        internal int MaximumFramesPerWindow { get; }

        internal long WindowMilliseconds { get; }

        internal bool IsReserved => Direction == OpDirection.None;
        internal bool IsMetered => MaximumFramesPerWindow > 0 && WindowMilliseconds > 0L;
    }

    /// <summary>The answer of <see cref="MultiplayerSaveLanePolicy.JudgeSender"/>, cheapest refusal first.</summary>
    internal enum MultiplayerSaveSenderVerdict : byte
    {
        Allowed = 1,

        /// <summary>The kind is reserved (the legacy import); no role may send or read it yet.</summary>
        Reserved,

        /// <summary>There is no session, or no sender, to judge.</summary>
        NoSession,

        /// <summary>The local role does not read this kind: a host was sent a host-authored kind, or a member a member-authored one.</summary>
        WrongDirection,

        /// <summary>A host-authored kind whose sender is not the session's host and exact lobby owner, or a member-authored kind that claims to come from the host.</summary>
        WrongHost,

        /// <summary>A member-authored kind from a peer that is not a current, compatibility-validated member.</summary>
        NotAdmitted
    }

    /// <summary>The answer of <see cref="MultiplayerSaveLanePolicy.JudgeUploadSender"/>.</summary>
    internal enum MultiplayerSaveUploadSender : byte
    {
        /// <summary>The record's owner is on the round's roster and is the authenticated sender.</summary>
        Allowed = 1,

        /// <summary>The record's owner is not a member the round asked (the host and outsiders included).</summary>
        NotOnRoster,

        /// <summary>The authenticated sender is not the record's owner.</summary>
        SenderNotOwner
    }

    /// <summary>
    /// The per-kind policy of the multiplayer save lane (opcode 132): one reviewed row per inner
    /// kind, and the pure rules the receive order applies with them. Like the opcode-124 kind rows,
    /// the table is checked before any handler reads a payload, so a kind added without a row, or
    /// re-aimed, is a refused frame and a failing test rather than an implicit rule.
    /// <para>
    /// The frame budgets are provisional, chosen from the cadence of a legitimate peer with
    /// headroom and not measured against live sessions; each is pinned so that a change is a
    /// visible decision. The coordinator starts at most one checkpoint every five seconds, so a
    /// legitimate round is at most twelve a minute. Changing a number here is a policy decision.
    /// </para>
    /// </summary>
    internal static class MultiplayerSaveLanePolicy
    {
        /// <summary>The ask and the thaw: at most twelve rounds a minute, with room to repeat a thaw.</summary>
        internal const int RoundFramesPerWindow = 64;

        internal const long RoundWindowMilliseconds = 60L * 1000L;

        /// <summary>
        /// An ask makes a member capture its character and upload it, so it is metered more
        /// tightly than the thaw it must never miss.
        /// </summary>
        internal const int AskFramesPerWindow = 16;

        internal const long AskWindowMilliseconds = 60L * 1000L;

        /// <summary>
        /// One 2 MiB body is 32 chunks, and a second round may start five seconds after the
        /// first: sixty-four chunks in half a minute is two full uploads.
        /// </summary>
        internal const int UploadFramesPerWindow = 64;

        internal const long UploadWindowMilliseconds = 30L * 1000L;

        /// <summary>
        /// A person pressing Save; repeats of one request id count too. Six frames in half a
        /// minute is a few presses and a few retries, and the request ledger spaces new requests.
        /// </summary>
        internal const int SaveRequestFramesPerWindow = 6;

        internal const long SaveRequestWindowMilliseconds = 30L * 1000L;

        /// <summary>A request is answered at most twice (started, then the outcome), and a repeat replays.</summary>
        internal const int SaveResultFramesPerWindow = 16;

        internal const long SaveResultWindowMilliseconds = 30L * 1000L;

        private static readonly MultiplayerSaveKindRow[] Rows =
        {
            new MultiplayerSaveKindRow(MultiplayerSaveMessageKind.Ask,
                OpDirection.HostToClient, OpDirection.HostToClient,
                MultiplayerSaveOwnership.HostRound, MultiplayerSaveAdmission.HostToAddressedMember,
                AskFramesPerWindow, AskWindowMilliseconds),
            new MultiplayerSaveKindRow(MultiplayerSaveMessageKind.Upload,
                OpDirection.ClientToHost, OpDirection.ClientToHost,
                MultiplayerSaveOwnership.SenderOwnBody, MultiplayerSaveAdmission.AskedMemberForItself,
                UploadFramesPerWindow, UploadWindowMilliseconds),
            new MultiplayerSaveKindRow(MultiplayerSaveMessageKind.SaveRequest,
                OpDirection.ClientToHost, OpDirection.ClientToHost,
                MultiplayerSaveOwnership.SenderOwnRequest, MultiplayerSaveAdmission.AdmittedMemberForItself,
                SaveRequestFramesPerWindow, SaveRequestWindowMilliseconds),
            new MultiplayerSaveKindRow(MultiplayerSaveMessageKind.SaveResult,
                OpDirection.HostToClient, OpDirection.HostToClient,
                MultiplayerSaveOwnership.SenderOwnRequest, MultiplayerSaveAdmission.HostToAddressedMember,
                SaveResultFramesPerWindow, SaveResultWindowMilliseconds),
            new MultiplayerSaveKindRow(MultiplayerSaveMessageKind.CutReleased,
                OpDirection.HostToClient, OpDirection.HostToClient,
                MultiplayerSaveOwnership.HostRound, MultiplayerSaveAdmission.HostToAddressedMember,
                RoundFramesPerWindow, RoundWindowMilliseconds),
            new MultiplayerSaveKindRow(MultiplayerSaveMessageKind.LegacyPrepare,
                OpDirection.None, OpDirection.HostToClient,
                MultiplayerSaveOwnership.LegacyClaim, MultiplayerSaveAdmission.Refused, 0, 0L),
            new MultiplayerSaveKindRow(MultiplayerSaveMessageKind.LegacyRefusal,
                OpDirection.None, OpDirection.ClientToHost,
                MultiplayerSaveOwnership.LegacyClaim, MultiplayerSaveAdmission.Refused, 0, 0L)
        };

        /// <summary>The reviewed rows, in kind order.</summary>
        internal static int RowCount => Rows.Length;

        internal static MultiplayerSaveKindRow GetRow(int index)
        {
            if (index < 0 || index >= Rows.Length) throw new ArgumentOutOfRangeException(nameof(index));
            return Rows[index];
        }

        /// <summary>The reviewed row of a known kind; false, and no row, for anything else.</summary>
        internal static bool TryGetRow(MultiplayerSaveMessageKind kind, out MultiplayerSaveKindRow row)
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

        /// <summary>
        /// The world scope every kind inherits from the opcode: world-generation scoped, so a frame
        /// travels only inside the exact session and active generation's envelope.
        /// </summary>
        internal static WorldMessageScope LaneWorldScope
            => WorldMessageScopePolicy.TryGetScope(Op.MultiplayerSave, out WorldMessageScope scope)
                ? scope : WorldMessageScope.None;

        /// <summary>The session requirement every kind inherits from the opcode: a live session in the current lobby.</summary>
        internal static SessionRequirement LaneSessionRequirement
            => SessionAdmissionPolicy.TryGetRequirement(Op.MultiplayerSave, out SessionRequirement requirement)
                ? requirement : SessionRequirement.None;

        /// <summary>
        /// Whether a frame of this kind may be exchanged between these roles. Reserved and unknown
        /// kinds are never allowed; a host-authored kind is read only by a member from the host, and
        /// a member-authored kind only by the host from a member.
        /// </summary>
        internal static bool IsKindAllowed(MultiplayerSaveMessageKind kind, bool localIsHost,
            bool senderIsHost)
            => TryGetRow(kind, out MultiplayerSaveKindRow row) && !row.IsReserved &&
               OpcodeDirectionPolicy.IsAllowed(row.Direction, localIsHost, senderIsHost);

        /// <summary>
        /// Whether the local role is the one that reads this kind: a client reads what the host
        /// sends, the host reads what a member sends. Reserved and unknown kinds are read by no one.
        /// </summary>
        internal static bool IsReadBy(MultiplayerSaveMessageKind kind, bool localIsHost)
            => TryGetRow(kind, out MultiplayerSaveKindRow row) && !row.IsReserved &&
               (row.Direction == OpDirection.HostToClient ? !localIsHost : localIsHost);

        /// <summary>
        /// The sender half of admission, cheapest refusal first: the kind must not be reserved; the
        /// local role must be the one that reads the kind (a client reads what the host sends, the
        /// host reads what a member sends); a host-authored kind must come from the session's host
        /// and exact lobby owner; a member-authored kind must come from an admitted member that is
        /// in no sense the host. The caller supplies the facts it read from the lobby; this decides.
        /// </summary>
        internal static MultiplayerSaveSenderVerdict JudgeSender(MultiplayerSaveMessageKind kind,
            MultiplayerSaveSession session, bool localIsHost, ulong sender,
            bool senderIsExactLobbyOwner, bool senderIsAdmittedMember)
        {
            if (!TryGetRow(kind, out MultiplayerSaveKindRow row) || row.IsReserved)
                return MultiplayerSaveSenderVerdict.Reserved;
            if (session == null || sender == 0UL) return MultiplayerSaveSenderVerdict.NoSession;

            bool claimsHost = sender == session.HostSteamId;
            if (row.Direction == OpDirection.HostToClient)
            {
                if (localIsHost) return MultiplayerSaveSenderVerdict.WrongDirection;
                return claimsHost && senderIsExactLobbyOwner
                    ? MultiplayerSaveSenderVerdict.Allowed : MultiplayerSaveSenderVerdict.WrongHost;
            }

            if (!localIsHost) return MultiplayerSaveSenderVerdict.WrongDirection;
            if (claimsHost || senderIsExactLobbyOwner) return MultiplayerSaveSenderVerdict.WrongHost;
            return senderIsAdmittedMember
                ? MultiplayerSaveSenderVerdict.Allowed : MultiplayerSaveSenderVerdict.NotAdmitted;
        }

        /// <summary>
        /// The upload rule: the record's owner must be a member the round asked (the host is never
        /// asked) and must be the authenticated sender. Neither the frame's claim of who it is for
        /// nor the order of the frames can make a member upload another's body.
        /// </summary>
        internal static MultiplayerSaveUploadSender JudgeUploadSender(ulong authenticatedSender,
            ulong recordOwner, IList<ulong> askedRoster)
        {
            if (recordOwner == 0UL || askedRoster == null || !Contains(askedRoster, recordOwner))
                return MultiplayerSaveUploadSender.NotOnRoster;
            return authenticatedSender == recordOwner
                ? MultiplayerSaveUploadSender.Allowed
                : MultiplayerSaveUploadSender.SenderNotOwner;
        }

        private static bool Contains(IList<ulong> roster, ulong member)
        {
            for (int i = 0; i < roster.Count; i++)
                if (roster[i] == member) return true;
            return false;
        }
    }
}
