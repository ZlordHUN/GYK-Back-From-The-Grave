using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Everything the host runtime of the multiplayer save needs from the game, as one port: the
    /// session the lane names, the reliable ordered stream to a member, the lobby's names, the host's
    /// chat and the log. The production implementation binds it to the Steam transport; the tests
    /// supply a double. Nothing here is asked more than the call needs.
    /// </summary>
    internal interface IMultiplayerSaveHostPort
    {
        /// <summary>
        /// The session this peer is hosting now, as every frame of the lane names it (lobby, host,
        /// session epoch and active world generation). False when there is none: this peer is not the
        /// host of an accepted session, or its world generation is not active.
        /// </summary>
        bool TryReadSession(out MultiplayerSaveSession session);

        /// <summary>
        /// Puts one encoded lane frame on the reliable, ordered stream to one member, inside the
        /// world-generation envelope. <paramref name="stillCurrent"/> is asked again before the bytes
        /// leave; a frame whose session has ended is dropped. True means the frame was queued.
        /// </summary>
        bool TrySend(ulong member, byte[] frame, Func<bool> stillCurrent);

        /// <summary>A member's name as the lobby shows it; null or empty when it has none.</summary>
        string NameOf(ulong steamId);

        /// <summary>One system line in the host's own chat.</summary>
        void Chat(string line);

        /// <summary>
        /// One chat line to each of the given members, on the lobby's own chat lane (no frame of this
        /// lane carries a name). The host says who saved the game to the players who did not ask for it.
        /// </summary>
        void ChatToMembers(IReadOnlyList<ulong> members, string line);

        void Log(string line);
    }

    /// <summary>
    /// The host's real <see cref="IHostCheckpointRecordTransport"/> over opcode 132: each ask becomes
    /// an ask frame to the asked member, inside the world-generation envelope, on the reliable ordered
    /// stream, bound to the session it was made in. The upload collector of the round is opened by the
    /// first ask, before it is sent, so a body can never arrive for an ask nobody registered. The same
    /// object sends the results to the requester and the thaw to the members, and hands the host's
    /// receive path the collector's verdict on each chunk.
    /// </summary>
    internal sealed class MultiplayerSaveHostTransport : IHostCheckpointRecordTransport
    {
        private readonly IMultiplayerSaveHostPort port;
        private readonly object sync = new object();
        private MultiplayerSaveUploadAssembler collector;

        internal MultiplayerSaveHostTransport(IMultiplayerSaveHostPort hostPort)
        {
            if (hostPort == null) throw new ArgumentNullException(nameof(hostPort));
            port = hostPort;
        }

        /// <summary>True from the first ask of a round until it is closed at the round's exit.</summary>
        internal bool IsCollecting
        {
            get
            {
                lock (sync) return collector != null && collector.IsOpen;
            }
        }

        /// <summary>The members the open round asked whose body is not in hand yet; ascending.</summary>
        internal ulong[] CopyWaitingMembers()
        {
            lock (sync) return collector == null ? new ulong[0] : collector.CopyWaitingMembers();
        }

        public bool TryAsk(HostCheckpointRecordAsk ask, out string refusal)
        {
            refusal = "the ask could not be sent";
            if (ask == null) return false;
            if (!port.TryReadSession(out MultiplayerSaveSession session) || session == null)
            {
                refusal = "the session could not be read";
                return false;
            }
            if (HostCheckpointRoundWire.SessionIdOf(session) != ask.SessionId)
            {
                refusal = "the ask is for another session";
                return false;
            }

            MultiplayerSaveUploadAssembler open;
            lock (sync)
            {
                // One collector per round: the first ask of a round opens a fresh one, and a collector
                // of an earlier round (or of another session) is never reused.
                if (collector == null || !collector.IsOpen || collector.CurrentRoundId != ask.RoundId ||
                    !collector.Session.Equals(session))
                {
                    collector?.Close();
                    collector = new MultiplayerSaveUploadAssembler(session);
                }
                open = collector;
            }
            if (!HostCheckpointRoundWire.TryRegisterAsk(open, ask))
            {
                refusal = "the ask could not be registered for the upload";
                return false;
            }
            if (!HostCheckpointRoundWire.TryCreateAskFrame(ask, session,
                    out MultiplayerSaveMessageCodec.Frame frame) ||
                !MultiplayerSaveMessageCodec.TryEncode(frame, out byte[] bytes))
            {
                refusal = "the ask could not be framed";
                return false;
            }
            Guid round = ask.RoundId;
            if (!port.TrySend(ask.ActorSteamId, bytes, () => IsAskCurrent(session, round)))
            {
                refusal = "the ask could not be put on the stream";
                return false;
            }
            refusal = string.Empty;
            return true;
        }

        /// <summary>
        /// Hands one chunk frame, with its authenticated sender, to the open round's collector. With no
        /// round collecting nothing is kept.
        /// </summary>
        internal MultiplayerSaveChunkVerdict AcceptChunk(ulong authenticatedSender,
            MultiplayerSaveMessageCodec.Frame frame, out MultiplayerSaveCompletedUpload completed)
        {
            completed = null;
            MultiplayerSaveUploadAssembler open;
            lock (sync) open = collector;
            if (open == null) return MultiplayerSaveChunkVerdict.NotCollecting;
            return open.Accept(authenticatedSender, frame, out completed);
        }

        /// <summary>Drops the round's collector and every partial body in it.</summary>
        internal void CloseRound()
        {
            MultiplayerSaveUploadAssembler open;
            lock (sync)
            {
                open = collector;
                collector = null;
            }
            open?.Close();
        }

        /// <summary>
        /// One answer to one save request, to the requester alone, bound to the session it was made in.
        /// False when it could not be framed or queued.
        /// </summary>
        internal bool TrySendResult(ulong requester, Guid requestId, MultiplayerSaveResult result)
        {
            if (!port.TryReadSession(out MultiplayerSaveSession session) || session == null ||
                !MultiplayerSaveMessageCodec.Frame.TryCreateSaveResult(session, requestId, result,
                    out MultiplayerSaveMessageCodec.Frame frame) ||
                !MultiplayerSaveMessageCodec.TryEncode(frame, out byte[] bytes))
                return false;
            return port.TrySend(requester, bytes, () => IsSessionCurrent(session));
        }

        /// <summary>
        /// The thaw: one cut-released frame with the round's outcome to every member of the roster but
        /// the host, whether or not it was reached by an ask. Returns how many were queued.
        /// </summary>
        internal int SendCutReleased(Guid roundId, IReadOnlyList<ulong> roster,
            MultiplayerSaveCutOutcome outcome)
        {
            if (roster == null || !port.TryReadSession(out MultiplayerSaveSession session) ||
                session == null ||
                !MultiplayerSaveMessageCodec.Frame.TryCreateCutReleased(session, roundId, outcome,
                    out MultiplayerSaveMessageCodec.Frame frame) ||
                !MultiplayerSaveMessageCodec.TryEncode(frame, out byte[] bytes))
                return 0;
            int queued = 0;
            for (int i = 0; i < roster.Count; i++)
            {
                ulong member = roster[i];
                if (member == 0UL || member == session.HostSteamId) continue;
                if (port.TrySend(member, (byte[])bytes.Clone(), () => IsSessionCurrent(session)))
                    queued++;
            }
            return queued;
        }

        private bool IsSessionCurrent(MultiplayerSaveSession session)
            => port.TryReadSession(out MultiplayerSaveSession now) && session.Equals(now);

        // An ask that is still waiting to leave is dropped when its round is over: nobody should be
        // frozen by an ask of a round that has already ended.
        private bool IsAskCurrent(MultiplayerSaveSession session, Guid roundId)
        {
            lock (sync)
            {
                if (collector == null || !collector.IsOpen || collector.CurrentRoundId != roundId)
                    return false;
            }
            return IsSessionCurrent(session);
        }
    }
}
