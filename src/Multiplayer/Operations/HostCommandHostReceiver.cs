using System;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// What became of one received request message on the host. Only
    /// <see cref="Answered"/> sends anything, and it sends exactly one result.
    /// The other values say why nothing was sent; the caller may log them.
    /// </summary>
    public enum HostCommandReceiveOutcome : byte
    {
        None = 0,

        /// <summary>The sender is not an admitted member. Refused before decode.</summary>
        NotAdmitted,

        /// <summary>The message is not one request message. Refused before dispatch.</summary>
        MalformedMessage,

        /// <summary>
        /// The dispatcher dropped the frame: an undecodable frame, a frame that
        /// names another actor, or a host fault. No answer is owed or sent.
        /// </summary>
        Dropped,

        /// <summary>The dispatcher built one result and it was sent once.</summary>
        Answered,

        /// <summary>The dispatcher built a result that could not be wrapped. Nothing was sent.</summary>
        ResultNotWrapped,

        /// <summary>A heads query was malformed, named another actor or a stale epoch. No answer; nothing counted.</summary>
        HeadsQueryDropped,

        /// <summary>A heads query was valid but the member is over its answer window. No answer.</summary>
        HeadsQueryRateLimited,
        /// <summary>A station lease frame waits for the item hold to end. Nothing is sent yet.</summary>
        Held
    }

    /// <summary>
    /// The host's receive side of opcode 130. The composition owns one of
    /// these per session. It admits the sender, decodes the message bounds,
    /// and then takes one of two paths. A heads query (decision Z) goes to the
    /// heads query answerer, which answers with that member's heads notice. Any
    /// other frame goes to the dispatcher with the authenticated sender. Either
    /// way at most one message is sent, through a sink the caller supplies. The
    /// receiver keeps no state of its own; the answerer holds the per-member
    /// window.
    ///
    /// The transport sender is the only identity used. The frame's own actor
    /// field is checked against that sender, by the answerer for a query and by
    /// the dispatcher for a request. A heads query never reaches the dispatcher.
    /// </summary>
    public sealed class HostCommandHostReceiver
    {
        private readonly HostCommandDispatcher dispatcher;
        private readonly IHostCommandAuthority authority;
        private readonly HostCommandHeadsQueryAnswerer headsQueries;
        private readonly HostCommandLeaseHold leaseHold;

        public HostCommandHostReceiver(
            HostCommandDispatcher dispatcher,
            IHostCommandAuthority authority,
            HostCommandHeadsQueryAnswerer headsQueries)
            : this(dispatcher, authority, headsQueries, null)
        {
        }

        /// <summary>
        /// The receiver with the station lease's save-cut hold. A lease route
        /// frame that must wait is held here, ahead of the dispatcher.
        /// </summary>
        internal HostCommandHostReceiver(
            HostCommandDispatcher dispatcher,
            IHostCommandAuthority authority,
            HostCommandHeadsQueryAnswerer headsQueries,
            HostCommandLeaseHold leaseHold)
        {
            this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            this.authority = authority ?? throw new ArgumentNullException(nameof(authority));
            this.headsQueries = headsQueries ?? throw new ArgumentNullException(nameof(headsQueries));
            this.leaseHold = leaseHold;
        }

        /// <summary>
        /// Receive one message from <paramref name="senderSteamId"/>. The reply
        /// sink gets the opcode 131 message and the sender's Steam ID, at most
        /// once per call. nowTicks is the caller's monotonic time in
        /// 100-nanosecond ticks, used only by the dispatcher's budget.
        /// </summary>
        public HostCommandReceiveOutcome Receive(
            ulong senderSteamId,
            byte[] data,
            int length,
            long nowTicks,
            Action<ulong, byte[]> sendReply)
        {
            if (sendReply == null)
                throw new ArgumentNullException(nameof(sendReply));

            // Admission comes before the bytes are read. A sender outside the
            // session gets no decode, no dispatch and no answer.
            if (senderSteamId == 0UL || !authority.IsAdmittedActor(senderSteamId))
                return HostCommandReceiveOutcome.NotAdmitted;

            if (!HostCommandMessageCodec.TryGetRequestFrame(data, length,
                    out byte[] frame, out HostCommandCodecFailure _))
            {
                return HostCommandReceiveOutcome.MalformedMessage;
            }

            byte[] message;
            if (HostCommandHeadsQuery.IsHeadsQueryFrame(frame))
            {
                // A heads query is answered here and never dispatched. The
                // answerer checks the actor and epoch before it charges the window.
                switch (headsQueries.TryAnswer(senderSteamId, frame, authority.CurrentSessionEpoch,
                            nowTicks, out message))
                {
                    case HostCommandHeadsQueryOutcome.Answered:
                        break;
                    case HostCommandHeadsQueryOutcome.RateLimited:
                        return HostCommandReceiveOutcome.HeadsQueryRateLimited;
                    default:
                        return HostCommandReceiveOutcome.HeadsQueryDropped;
                }
            }
            else
            {
                if (leaseHold != null && leaseHold.ShouldHold(frame))
                    return leaseHold.Hold(senderSteamId, frame, nowTicks, sendReply);

                byte[] reply = dispatcher.TryHandle(senderSteamId, frame, nowTicks, out HostCommandDispatchReport _);
                if (reply == null)
                    return HostCommandReceiveOutcome.Dropped;

                if (!HostCommandMessageCodec.TryWrapResultFrame(reply, out message,
                        out HostCommandCodecFailure _))
                {
                    return HostCommandReceiveOutcome.ResultNotWrapped;
                }
            }

            sendReply(senderSteamId, message);
            return HostCommandReceiveOutcome.Answered;
        }
    }
}
