using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    // The seam between the host's record round (HostCheckpointRecordRound) and the multiplayer
    // save lane (opcode 132, MultiplayerSaveMessageCodec). The round speaks in its own values and
    // knows no wire; the lane speaks in plain frames and knows no round. This turns one into the
    // other and back, and checks that the session tuple a frame names is the very session the
    // round's binding was made for. Nothing here sends, receives or decides: the round still
    // checks every upload it is offered, and the typed admission still judges every body.

    /// <summary>
    /// Conversions between the record round's values and the lane's frames: the ask and the upload,
    /// the coordinator's request for a save, and every answer the round can give. The round's session
    /// id is derived from lobby, session epoch and host
    /// (<see cref="HostCheckpointCensusPolicy.DeriveSessionId"/>), so a frame carries those three
    /// and the world generation instead of the derived id, and a reader derives the id itself.
    /// </summary>
    internal static class HostCheckpointRoundWire
    {
        /// <summary>The round's session id for the session a frame names.</summary>
        internal static Guid SessionIdOf(MultiplayerSaveSession session)
            => session == null
                ? Guid.Empty
                : HostCheckpointCensusPolicy.DeriveSessionId(session.LobbyId, session.SessionEpoch,
                    session.HostSteamId);

        /// <summary>
        /// The ask frame for one client of the round. The session tuple must name the very
        /// session the ask is bound to, and the asked client cannot be the host.
        /// </summary>
        internal static bool TryCreateAskFrame(HostCheckpointRecordAsk ask,
            MultiplayerSaveSession session, out MultiplayerSaveMessageCodec.Frame frame)
        {
            frame = null;
            if (ask == null || session == null || SessionIdOf(session) != ask.SessionId) return false;
            return MultiplayerSaveMessageCodec.Frame.TryCreateAsk(session, ask.RoundId,
                ask.ActorSteamId, ask.ParentHead, ask.ExpectedRevision, out frame);
        }

        /// <summary>The round's ask a decoded ask frame stands for.</summary>
        internal static bool TryReadAsk(MultiplayerSaveMessageCodec.Frame frame,
            out HostCheckpointRecordAsk ask)
        {
            ask = null;
            if (frame == null || frame.Kind != MultiplayerSaveMessageKind.Ask) return false;
            return HostCheckpointRecordAsk.TryCreate(frame.RoundId, SessionIdOf(frame.Session),
                frame.ParentHead, frame.MemberSteamId, frame.ExpectedRevision, out ask);
        }

        /// <summary>
        /// Tells the upload collector about one ask, before the ask is sent: the first ask opens
        /// the collector for its round and parent head, and each ask adds the member it names with
        /// the revision it was asked for. Every ask must be of the collector's session and of the
        /// one round. False leaves the collector as it was; the caller then fails the round.
        /// </summary>
        internal static bool TryRegisterAsk(MultiplayerSaveUploadAssembler collector,
            HostCheckpointRecordAsk ask)
        {
            if (collector == null || ask == null || SessionIdOf(collector.Session) != ask.SessionId)
                return false;
            bool opened = false;
            if (!collector.IsOpen)
            {
                if (!collector.TryOpen(ask.RoundId, ask.ParentHead)) return false;
                opened = true;
            }
            else if (collector.CurrentRoundId != ask.RoundId ||
                !ask.ParentHead.Equals(collector.CurrentParentHead))
            {
                return false;
            }
            if (collector.TryExpect(ask.ActorSteamId, ask.ExpectedRevision)) return true;
            if (opened) collector.Close();
            return false;
        }

        /// <summary>
        /// The coordinator's request for a save frame: the authenticated sender the transport reported,
        /// and the session the frame names. The frame's tuple is not trusted for anything else: the
        /// coordinator compares the id derived from it with its own census and answers a request of
        /// another session as rejected.
        /// </summary>
        internal static bool TryCreateRequest(ulong authenticatedSenderSteamId,
            MultiplayerSaveMessageCodec.Frame frame, out HostCheckpointRequest request)
        {
            request = null;
            if (frame == null || frame.Kind != MultiplayerSaveMessageKind.SaveRequest) return false;
            return HostCheckpointRequest.TryCreate(authenticatedSenderSteamId,
                SessionIdOf(frame.Session), out request);
        }

        /// <summary>
        /// What the requester is told about one answer of the round. The coordinator's answers keep
        /// their own values (Accepted names the head, Busy and Rejected their reason and the time to
        /// wait, Failed its stage and cause). A failure of the round itself, before the coordinator
        /// ran, is told as a failure at the step the round stood in for: the parent for a round that
        /// could not open on it, the records for every other, with the coordinator's nearest cause, the
        /// round's own cause and the members who had not answered. False means there is nothing
        /// sensible to say: an answer with no coordinator result, or a failure with no cause. The
        /// round causes that are found before anyone is frozen are told at the step they stand in
        /// for: the parent for a keeper holding tracked story items, the receipts for the interval
        /// store, and the publish for an earlier interrupted save.
        /// </summary>
        internal static bool TryCreateResult(HostCheckpointRoundResult result,
            out MultiplayerSaveResult wire)
            => TryCreateResult(result, 0UL, out wire);

        /// <summary>
        /// As above for a host that is known: the host is never among the members a failure names on
        /// the wire (it is never asked), so a failure that concerns the host (its keeper holds tracked
        /// story items) is told without naming anyone, and the others it names stay.
        /// </summary>
        internal static bool TryCreateResult(HostCheckpointRoundResult result, ulong hostSteamId,
            out MultiplayerSaveResult wire)
        {
            wire = null;
            if (result == null) return false;
            if (result.Kind == HostCheckpointRoundResultKind.Answered)
            {
                HostCheckpointResult answer = result.Coordinator;
                if (answer == null) return false;
                switch (answer.Kind)
                {
                    case HostCheckpointResultKind.Accepted:
                        return MultiplayerSaveResult.TryAccepted(answer.Head, out wire);
                    case HostCheckpointResultKind.Busy:
                        return MultiplayerSaveResult.TryBusy(answer.Reason, 0U, out wire);
                    case HostCheckpointResultKind.Rejected:
                        return MultiplayerSaveResult.TryRejected(answer.Reason,
                            ClampRetryAfter(answer.RetryAfterMilliseconds), out wire);
                    case HostCheckpointResultKind.Failed:
                        return MultiplayerSaveResult.TryFailed(answer.Stage, answer.Cause,
                            HostCheckpointRoundCause.None, null, out wire);
                    default:
                        return false;
                }
            }
            if (result.Kind != HostCheckpointRoundResultKind.Failed ||
                result.Cause == HostCheckpointRoundCause.None) return false;
            ulong[] named = result.CopyMissingMembers();
            if (hostSteamId != 0UL && Array.IndexOf(named, hostSteamId) >= 0)
            {
                var others = new List<ulong>(named.Length);
                for (int i = 0; i < named.Length; i++)
                    if (named[i] != hostSteamId) others.Add(named[i]);
                named = others.ToArray();
            }
            return MultiplayerSaveResult.TryFailed(StageOf(result.Cause), CauseOf(result.Cause),
                result.Cause, named, out wire);
        }

        /// <summary>The step a failure of the round stands in for.</summary>
        internal static HostCheckpointStage StageOf(HostCheckpointRoundCause cause)
        {
            switch (cause)
            {
                case HostCheckpointRoundCause.MemberNotEnrolled:
                case HostCheckpointRoundCause.ParentUnavailable:
                case HostCheckpointRoundCause.ArtifactCustody:
                    return HostCheckpointStage.Parent;
                case HostCheckpointRoundCause.IntervalPresent:
                case HostCheckpointRoundCause.IntervalUnreadable:
                    return HostCheckpointStage.Receipts;
                case HostCheckpointRoundCause.RecoveryRequired:
                    return HostCheckpointStage.Publish;
                default:
                    return HostCheckpointStage.Records;
            }
        }

        /// <summary>The coordinator's nearest cause for a failure of the round.</summary>
        internal static HostCheckpointCause CauseOf(HostCheckpointRoundCause cause)
        {
            switch (cause)
            {
                case HostCheckpointRoundCause.CensusChanged: return HostCheckpointCause.CensusChanged;
                case HostCheckpointRoundCause.AuthorityLost: return HostCheckpointCause.AuthorityLost;
                case HostCheckpointRoundCause.HeadChanged: return HostCheckpointCause.HeadChanged;
                case HostCheckpointRoundCause.Cancelled: return HostCheckpointCause.Aborted;
                case HostCheckpointRoundCause.Fault: return HostCheckpointCause.Fault;
                case HostCheckpointRoundCause.InvalidOutput: return HostCheckpointCause.InvalidOutput;
                default: return HostCheckpointCause.Refused;
            }
        }

        private static uint ClampRetryAfter(long milliseconds)
            => milliseconds <= 0L ? 0U
                : milliseconds >= MultiplayerSaveMessageCodec.MaximumRetryAfterMilliseconds
                    ? MultiplayerSaveMessageCodec.MaximumRetryAfterMilliseconds
                    : (uint)milliseconds;

        /// <summary>
        /// The round's upload value for a body the collector completed, bound to the authenticated
        /// sender the transport reported. The round's offer checks the rest.
        /// </summary>
        internal static bool TryCreateUploadedBody(ulong authenticatedSenderSteamId,
            MultiplayerSaveCompletedUpload completed, out HostCheckpointUploadedBody upload)
        {
            upload = null;
            if (completed == null) return false;
            return HostCheckpointUploadedBody.TryCreate(authenticatedSenderSteamId,
                completed.RoundId, SessionIdOf(completed.Session), completed.ParentHead,
                completed.MemberSteamId, completed.ExpectedRevision, completed.CopyBody(), out upload);
        }
    }
}
