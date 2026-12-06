using System;
using System.Collections.Generic;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The save-cut hold of the station lease route (decision AK). While the
    /// item hold is on, or an earlier held frame waits, an admitted
    /// craft.station:lease:v1 frame is queued here, ahead of the dispatcher,
    /// in arrival order. When the hold ends the frames are dispatched in that
    /// order, as the craft lane's own held requests were. The bounds are the
    /// craft lane's (SaveCutHeldQueue: 32 per sender, 128 in all). The queue
    /// is a small copy here, because the craft lane's type lives in a file
    /// that the portable suites do not compile; a source pin checks the bounds.
    ///
    /// A held frame that passes the 2.5-second deadline, that overflows the
    /// queue, or that is released when its sender leaves or the session ends,
    /// is answered with lease result code 7 ("held, not decided"). That answer
    /// is built here and never reaches the dispatcher or the intent ledger, so
    /// a retry with the same intent is decided fresh.
    ///
    /// Not synchronized: it belongs to the one thread that handles received
    /// messages, as the dispatcher does.
    /// </summary>
    internal sealed class HostCommandLeaseHold
    {
        /// <summary>
        /// 2.5 seconds in 100-nanosecond ticks: half of the client's five-second
        /// pending window, the bound the craft lane gave its held requests.
        /// </summary>
        internal const long AnswerDeadlineTicks = 25000000L;

        /// <summary>The craft lane's per-sender bound (SaveCutHeldQueue.DefaultPerSenderCap).</summary>
        internal const int PerSenderCap = 32;

        /// <summary>The craft lane's total bound (SaveCutHeldQueue.DefaultTotalCap).</summary>
        internal const int TotalCap = 128;

        private sealed class HeldFrame
        {
            internal ulong Sender;
            internal byte[] Frame;
            internal long AdmittedTicks;
            internal Action<ulong, byte[]> Reply;
        }

        private readonly List<HeldFrame> queue = new List<HeldFrame>();
        private readonly IHostCommandAuthority authority;
        private readonly HostCommandDispatcher dispatcher;
        private readonly Func<bool> saveCutHolding;
        private Action<string> log;

        internal HostCommandLeaseHold(
            IHostCommandAuthority authority,
            HostCommandDispatcher dispatcher,
            Func<bool> saveCutHolding,
            Action<string> log)
        {
            this.authority = authority ?? throw new ArgumentNullException(nameof(authority));
            this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            this.saveCutHolding = saveCutHolding ?? throw new ArgumentNullException(nameof(saveCutHolding));
            this.log = log;
        }

        /// <summary>The sink for the one summary line a drain or a release writes. Set once per session.</summary>
        internal void AttachLog(Action<string> sink)
        {
            log = sink;
        }

        /// <summary>Entries waiting in the queue, for tests and the startup line.</summary>
        internal int Count => queue.Count;

        private int CountFor(ulong sender)
        {
            int count = 0;
            for (int i = 0; i < queue.Count; i++)
                if (queue[i].Sender == sender) count++;
            return count;
        }

        /// <summary>
        /// Whether this frame must wait now: it is a station lease route frame,
        /// and the item hold is on or an earlier held frame still waits. Any
        /// other frame goes straight to the dispatcher.
        /// </summary>
        internal bool ShouldHold(byte[] frame)
        {
            if (!IsLeaseRouteFrame(frame))
                return false;
            return queue.Count != 0 || saveCutHolding();
        }

        /// <summary>
        /// Queue one held frame. A full queue refuses this frame only, and it
        /// is answered with code 7 at once. Returns Held when it waits.
        /// </summary>
        internal HostCommandReceiveOutcome Hold(ulong sender, byte[] frame, long nowTicks,
            Action<ulong, byte[]> reply)
        {
            var held = new HeldFrame
            {
                Sender = sender,
                Frame = frame,
                AdmittedTicks = nowTicks,
                Reply = reply
            };
            if (sender != 0UL && CountFor(sender) < PerSenderCap && queue.Count < TotalCap)
            {
                queue.Add(held);
                return HostCommandReceiveOutcome.Held;
            }
            return AnswerNotDecided(held);
        }

        /// <summary>
        /// Dispatch the held frames in arrival order while the hold is off. A
        /// frame past its deadline is answered with code 7 and is not
        /// dispatched. A frame the dispatcher drops gets no answer, as it would
        /// not get one from the receiver.
        /// </summary>
        internal void Drain(long nowTicks)
        {
            int dispatched = 0;
            int notDecided = 0;
            while (queue.Count != 0 && !saveCutHolding())
            {
                HeldFrame held = queue[0];
                queue.RemoveAt(0);
                if (nowTicks - held.AdmittedTicks > AnswerDeadlineTicks)
                {
                    notDecided++;
                    AnswerNotDecided(held);
                    continue;
                }

                byte[] reply = dispatcher.TryHandle(held.Sender, held.Frame, nowTicks,
                    out HostCommandDispatchReport _);
                if (reply == null ||
                    !HostCommandMessageCodec.TryWrapResultFrame(reply, out byte[] message,
                        out HostCommandCodecFailure _))
                {
                    continue;
                }
                dispatched++;
                SendTo(held, message);
            }
            LogDrain("the item hold's release", dispatched, notDecided);
        }

        /// <summary>A peer left: its held frames are answered with code 7, if the send can still reach it.</summary>
        internal void ReleaseSender(ulong sender)
        {
            var forgotten = new List<HeldFrame>();
            for (int i = queue.Count - 1; i >= 0; i--)
            {
                if (queue[i].Sender != sender) continue;
                forgotten.Insert(0, queue[i]);
                queue.RemoveAt(i);
            }
            for (int i = 0; i < forgotten.Count; i++)
                AnswerNotDecided(forgotten[i]);
            LogDrain("a peer's release", 0, forgotten.Count);
        }

        /// <summary>The session ended: every held frame is answered with code 7 and the queue is empty.</summary>
        internal void ReleaseAll()
        {
            HeldFrame[] ended = queue.ToArray();
            queue.Clear();
            for (int i = 0; i < ended.Length; i++)
                AnswerNotDecided(ended[i]);
            LogDrain("the end of the session", 0, ended.Length);
        }

        /// <summary>
        /// Whether the frame is a request of the station lease route. A frame
        /// that does not decode is not, and the dispatcher refuses it as before.
        /// </summary>
        internal static bool IsLeaseRouteFrame(byte[] frame)
        {
            return frame != null &&
                   HostCommandEnvelopeCodec.TryDecodeRequest(frame, out HostCommandRequest request,
                       out HostCommandCodecFailure _) &&
                   request.HandlerToken == CraftLeaseCommandHandler.StationLeaseToken;
        }

        /// <summary>
        /// The answer of a held frame that was not decided: a rejection whose
        /// result is code 7 and revision zero, with the host's current heads.
        /// It is not recorded anywhere, so the same intent is decided again
        /// when it is sent again.
        /// </summary>
        private HostCommandReceiveOutcome AnswerNotDecided(HeldFrame held)
        {
            if (!HostCommandEnvelopeCodec.TryDecodeRequest(held.Frame, out HostCommandRequest request,
                    out HostCommandCodecFailure _))
            {
                return HostCommandReceiveOutcome.Dropped;
            }

            if (!authority.TryGetHeads(request.ActorSteamId, out ulong campaignRevision,
                    out ulong characterRevision))
            {
                campaignRevision = 0UL;
                characterRevision = 0UL;
            }

            byte[] canonical = CraftLeaseCommandHandler.EncodeAnswer(CraftLeaseCommandHandler.NotDecidedCode, 0U);
            if (!HostCommandResult.TryCreate(
                    request.ActorSteamId,
                    request.SessionEpoch,
                    request.OperationId,
                    HostCommandDisposition.Rejected,
                    HostCommandRefusal.None,
                    false,
                    campaignRevision,
                    characterRevision,
                    request.ComputePayloadFingerprint(),
                    ActorOperationReceiptGate.ComputeResultFingerprint(canonical),
                    canonical,
                    out HostCommandResult result,
                    out HostCommandCodecFailure _))
            {
                return HostCommandReceiveOutcome.Dropped;
            }
            if (!HostCommandEnvelopeCodec.TryEncodeResult(result, out byte[] resultFrame,
                    out HostCommandCodecFailure _))
            {
                return HostCommandReceiveOutcome.Dropped;
            }
            if (!HostCommandMessageCodec.TryWrapResultFrame(resultFrame, out byte[] message,
                    out HostCommandCodecFailure _))
            {
                return HostCommandReceiveOutcome.ResultNotWrapped;
            }
            SendTo(held, message);
            return HostCommandReceiveOutcome.Answered;
        }

        private static void SendTo(HeldFrame held, byte[] message)
        {
            try
            {
                held.Reply?.Invoke(held.Sender, message);
            }
            catch (Exception)
            {
                // The sender may be gone. Nothing else depends on this answer.
            }
        }

        private void LogDrain(string when, int dispatched, int notDecided)
        {
            if (dispatched == 0 && notDecided == 0)
                return;
            log?.Invoke("[HostCommandRoutes] Held lease requests at " + when + ": dispatched " + dispatched +
                ", not decided " + notDecided + ".");
        }
    }
}
