using System;
using System.Globalization;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// The host's side of the multiplayer save lane while the host's own <c>EnableMultiplayerTypedSave</c>
    /// setting is off (Phase A slice NP4). The host's setting decides: a member always may send its save
    /// request, so the host answers it at once with Rejected and a plain reason
    /// (<see cref="HostCheckpointReason.SavingDisabled"/>) instead of dropping it, through the same receive
    /// gate, frame budget and request ledger as the running host runtime, so a flood costs no more than
    /// it does there. Every other frame stays dropped with one bounded log line: no round, no collector,
    /// no coordinator and no store exists here, and nothing is ever frozen. Single-threaded, main thread.
    /// </summary>
    internal sealed class MultiplayerSaveSwitchedOffHost
    {
        private readonly IMultiplayerSaveHostPort port;
        private readonly MultiplayerSaveHostTransport transport;
        private readonly Func<long> nowMilliseconds;
        private readonly MultiplayerSaveFrameBudget budget = new MultiplayerSaveFrameBudget();
        private readonly MultiplayerSaveRequestLedger ledger = new MultiplayerSaveRequestLedger();
        private readonly MultiplayerSaveRefusalLog refusals;

        internal MultiplayerSaveSwitchedOffHost(IMultiplayerSaveHostPort port, MultiplayerSaveRefusalLog refusalLog,
            Func<long> clock)
        {
            if (port == null) throw new ArgumentNullException(nameof(port));
            if (refusalLog == null) throw new ArgumentNullException(nameof(refusalLog));
            if (clock == null) throw new ArgumentNullException(nameof(clock));
            this.port = port;
            transport = new MultiplayerSaveHostTransport(port);
            refusals = refusalLog;
            nowMilliseconds = clock;
        }

        internal int LedgerSenders => ledger.SenderCount;

        internal int BudgetWindows => budget.Count;

        internal MultiplayerSaveReceiveVerdict Receive(ulong sender, byte[] data, int length,
            MultiplayerSaveReceiveContext context)
        {
            if (context == null || !context.LocalIsHost)
            {
                refusals.Note(sender, "a frame was refused: this peer is not hosting a save");
                return MultiplayerSaveReceiveVerdict.NoSession;
            }
            long now = nowMilliseconds();
            MultiplayerSaveReceiveVerdict verdict = MultiplayerSaveReceiveGate.TryAdmit(sender, data, length,
                context, budget, now, out MultiplayerSaveMessageCodec.Frame frame);
            if (verdict != MultiplayerSaveReceiveVerdict.Routed)
            {
                refusals.Note(sender, "a frame from " + sender.ToString(CultureInfo.InvariantCulture) +
                    " was refused: " + verdict);
                return verdict;
            }
            // The gate asks the lobby about the sender, and those answers can re-enter
            // session setup. Re-read the live session before recording or answering
            // anything for a frame judged against a replaced session.
            if (!port.TryReadSession(out MultiplayerSaveSession live) || live == null ||
                !live.Equals(context.Session))
            {
                refusals.Note(sender, "a frame from " + sender.ToString(CultureInfo.InvariantCulture) +
                    " was refused: the session changed while it was judged");
                return MultiplayerSaveReceiveVerdict.NoSession;
            }
            try
            {
                if (frame.Kind != MultiplayerSaveMessageKind.SaveRequest)
                {
                    refusals.Note(sender, "dropped a " + frame.Kind + " frame: multiplayer saving is turned off on this host");
                    return verdict;
                }
                Answer(sender, frame, now);
            }
            catch (Exception ex)
            {
                refusals.Note(sender, "a save request failed safely: " + ex.GetType().Name);
            }
            return verdict;
        }

        private void Answer(ulong sender, MultiplayerSaveMessageCodec.Frame frame, long now)
        {
            MultiplayerSaveRequestVerdict verdict = ledger.Admit(sender, frame.RequestId, now,
                out MultiplayerSaveResult replay, out uint retryAfter);
            MultiplayerSaveResult answer;
            switch (verdict)
            {
                case MultiplayerSaveRequestVerdict.New:
                    if (!MultiplayerSaveResult.TryRejected(HostCheckpointReason.SavingDisabled, 0U, out answer)) return;
                    ledger.Record(sender, frame.RequestId, answer, now);
                    break;
                case MultiplayerSaveRequestVerdict.Replay:
                    answer = replay;
                    break;
                case MultiplayerSaveRequestVerdict.TooSoon:
                    if (!MultiplayerSaveResult.TryRejected(HostCheckpointReason.RateLimited, retryAfter, out answer)) return;
                    break;
                case MultiplayerSaveRequestVerdict.SenderPending:
                    if (!MultiplayerSaveResult.TryRejected(HostCheckpointReason.SavingDisabled, 0U, out answer)) return;
                    break;
                default:
                    refusals.Note(sender, "a save request from " + sender.ToString(CultureInfo.InvariantCulture) +
                        " was dropped: " + verdict);
                    return;
            }
            if (answer != null) transport.TrySendResult(sender, frame.RequestId, answer);
        }

        /// <summary>A released player's entries go.</summary>
        internal void OnPeerLeft(ulong steamId)
        {
            if (steamId == 0UL) return;
            ledger.Forget(steamId);
            budget.Forget(steamId);
        }

        /// <summary>The session ended: everything remembered goes.</summary>
        internal void Clear()
        {
            ledger.Clear();
            budget.Clear();
            refusals.Clear();
        }
    }
}
