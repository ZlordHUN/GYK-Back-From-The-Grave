using System;
using System.Globalization;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// What a member does with the frames of the multiplayer save lane that only a member reads: the
    /// host's ask for its character body, the answer to its own save request, and the thaw. Slice NP4
    /// implements it; until then <see cref="MultiplayerSaveClientDrop"/> reads nothing and logs.
    /// </summary>
    internal interface IMultiplayerSaveClientHandler
    {
        /// <summary>
        /// One frame the receive gate admitted: its kind is host-authored, its sender is the session's host
        /// and the exact lobby owner, and an ask names this peer. The frame is untrusted content for the
        /// member's own state.
        /// </summary>
        void Handle(ulong hostSteamId, MultiplayerSaveMessageCodec.Frame frame);
    }

    /// <summary>
    /// The member side of slice NP3: it reads no frame. Every frame the gate admits is dropped with one
    /// bounded log line, because no client answers an ask until slice NP4, and a member that answered
    /// nothing is the reason the host's switch stays off.
    /// </summary>
    internal sealed class MultiplayerSaveClientDrop : IMultiplayerSaveClientHandler
    {
        private readonly MultiplayerSaveRefusalLog log;

        internal MultiplayerSaveClientDrop(MultiplayerSaveRefusalLog refusalLog)
        {
            if (refusalLog == null) throw new ArgumentNullException(nameof(refusalLog));
            log = refusalLog;
        }

        public void Handle(ulong hostSteamId, MultiplayerSaveMessageCodec.Frame frame)
        {
            log.Note(hostSteamId, "dropped a " + (frame == null ? "missing" : frame.Kind.ToString()) +
                " frame from the host: this version does not read it yet");
        }
    }

    /// <summary>
    /// The member's receive path of the lane: the same gate the host uses, with this peer's role and the
    /// session it is in, then the handler for what the gate admitted. A peer that is the host reads none
    /// of these kinds, and the gate says so before anything else happens.
    /// </summary>
    internal sealed class MultiplayerSaveClientSide
    {
        private readonly IMultiplayerSaveClientHandler handler;
        private readonly MultiplayerSaveFrameBudget budget = new MultiplayerSaveFrameBudget();
        private readonly MultiplayerSaveRefusalLog refusals;
        private readonly Func<long> nowMilliseconds;

        internal MultiplayerSaveClientSide(IMultiplayerSaveClientHandler clientHandler,
            MultiplayerSaveRefusalLog refusalLog, Func<long> clock)
        {
            if (clientHandler == null) throw new ArgumentNullException(nameof(clientHandler));
            if (refusalLog == null) throw new ArgumentNullException(nameof(refusalLog));
            if (clock == null) throw new ArgumentNullException(nameof(clock));
            handler = clientHandler;
            refusals = refusalLog;
            nowMilliseconds = clock;
        }

        /// <summary>
        /// Judges one frame from the authenticated sender and hands an admitted one to the handler. A
        /// refusal is logged through the bounded throttle and changes nothing else. A handler that
        /// throws costs one line.
        /// </summary>
        internal MultiplayerSaveReceiveVerdict Receive(ulong sender, byte[] data, int length,
            MultiplayerSaveReceiveContext context)
        {
            if (context == null || context.LocalIsHost)
            {
                refusals.Note(sender, "a frame was refused: this peer is not a member");
                return MultiplayerSaveReceiveVerdict.NoSession;
            }
            MultiplayerSaveReceiveVerdict verdict = MultiplayerSaveReceiveGate.TryAdmit(sender, data,
                length, context, budget, nowMilliseconds(), out MultiplayerSaveMessageCodec.Frame frame);
            if (verdict != MultiplayerSaveReceiveVerdict.Routed)
            {
                refusals.Note(sender, "a frame from " + sender.ToString(CultureInfo.InvariantCulture) +
                    " was refused: " + verdict);
                return verdict;
            }
            try { handler.Handle(sender, frame); }
            catch (Exception ex)
            {
                refusals.Note(sender, "the member's handler failed on a " + frame.Kind + " frame: " +
                    ex.GetType().Name);
            }
            return verdict;
        }

        /// <summary>Forgets what the host's budget windows remember, at a session boundary.</summary>
        internal void Clear()
        {
            budget.Clear();
            refusals.Clear();
        }
    }
}
