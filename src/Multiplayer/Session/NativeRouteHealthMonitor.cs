using System.Collections.Generic;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The session a native-route probe belongs to, as this player sees it: the
    /// lobby, the actor-operation session epoch both ends share, and this
    /// player's own transport nonce, which its frames carry.
    /// </summary>
    public readonly struct NativeRouteBinding
    {
        public NativeRouteBinding(ulong lobbyId, ulong sessionEpoch, ulong localTransportNonce)
        {
            LobbyId = lobbyId;
            SessionEpoch = sessionEpoch;
            LocalTransportNonce = localTransportNonce;
        }

        public ulong LobbyId { get; }
        public ulong SessionEpoch { get; }
        public ulong LocalTransportNonce { get; }

        /// <summary>False until the lobby, the epoch and the local nonce all exist.</summary>
        public bool IsBound => LobbyId != 0UL && SessionEpoch != 0UL && LocalTransportNonce != 0UL;
    }

    /// <summary>What one inbound probe frame turned out to be.</summary>
    public enum NativeRouteInbound : byte
    {
        /// <summary>
        /// Nothing changed: a malformed frame, another lobby or epoch, an
        /// incarnation the transport knows is not the sender's, a replayed
        /// probe, or an answer to nothing outstanding.
        /// </summary>
        Ignored = 0,

        /// <summary>
        /// A probe from the sender. It is answered and retained when the bounded
        /// monitor can track it.
        /// </summary>
        Probe = 1,

        /// <summary>The sender's answer to one of our outstanding probes.</summary>
        Answer = 2
    }

    /// <summary>
    /// The send and receive decisions of native-route health probing, kept free
    /// of Steam so they can be executed: which probe is due for whom, what an
    /// inbound probe or answer proves, what to answer, and the verdict through
    /// the liveness episodes the committed channel shares.
    ///
    /// The transport authenticates the sender, checks that it is a current
    /// lobby member and admits the frame before it gets here; it supplies the
    /// binding, the time, fresh identifiers and what it knows of the sender's
    /// nonce, and sends the frames it is given. The monitor retains valid inbound
    /// probe sequences in the bounded tracker before route commitment, but only
    /// <see cref="Begin"/> makes a peer eligible for judgement. Main-thread
    /// state: it reads no clock, writes no log and calls nothing back.
    ///
    /// Two rules beyond the tracker's:
    /// <list type="bullet">
    /// <item>A probe from a member this player does not yet judge is still answered
    /// and gets a bounded, unjudged sequence record. This preserves the replay
    /// fence and a loading hold that arrives before its native route commits. The
    /// two ends lock their routes separately, so for a moment one end can judge
    /// the other natively while the other does not; an unanswered prober would
    /// read a healthy peer as silent. If the bounded table is full, the probe is
    /// still answered but cannot be retained.</item>
    /// <item>When the transport knows the sender's nonce, the frame must carry
    /// it, which ties the frame to that process lifetime. When it does not,
    /// the lobby and epoch binding, the authenticated sender and the echo of a
    /// fresh identifier stand alone.</item>
    /// </list>
    /// </summary>
    public sealed class NativeRouteHealthMonitor
    {
        /// <summary>One tag byte, then the fixed probe body.</summary>
        public const int FrameBytes = 1 + PeerHealthProbeCodec.BodyBytes;

        /// <summary>The hold this player declares before a blocking load: the most a peer honours.</summary>
        public const byte LoadingHoldSeconds = NativeFallbackHealthPolicy.MaxDeclaredHoldSeconds;

        private readonly NativeFallbackProbeTracker tracker = new NativeFallbackProbeTracker();

        // Tracked peers that are judged. An entry made only to announce a hold
        // is not in it until its route locks native; its window restarts when
        // judging begins, so the time it went unjudged is never read as its
        // silence. Never larger than the tracker, which caps its peers.
        private readonly HashSet<ulong> judged = new HashSet<ulong>();

        /// <summary>Peers tracked now.</summary>
        public int Count => tracker.Count;

        public bool IsTracked(ulong peerId) => tracker.IsTracked(peerId);

        /// <summary>Whether the peer is judged now, rather than only tracked.</summary>
        public bool IsJudged(ulong peerId) => judged.Contains(peerId);

        /// <summary>
        /// Start or continue judging a peer whose native route has committed.
        /// Repeating it changes nothing, so it can run every tick. A peer that
        /// was tracked by inbound probes but not judged until now gets a fresh
        /// window from <paramref name="now"/>; its inbound sequence fence and
        /// declared hold are kept.
        /// </summary>
        public bool Begin(ulong peerId, float now)
        {
            bool alreadyTracked = tracker.IsTracked(peerId);
            if (!tracker.Begin(peerId, now))
                return false;
            if (judged.Add(peerId) && alreadyTracked)
                tracker.RestartObservation(peerId, now);
            return true;
        }

        /// <summary>
        /// Whether a periodic probe is due for a tracked peer, so the caller draws
        /// a fresh identifier only then. Reading it changes nothing.
        /// </summary>
        public bool IsProbeDue(ulong peerId, float now) => tracker.IsProbeDue(peerId, now);

        /// <summary>
        /// The periodic probe due for a tracked peer, as a frame to send. False
        /// when none is due, the peer is not tracked or its declared hold is
        /// running, the binding is incomplete, or the identifier is zero.
        /// </summary>
        public bool TryPrepareProbe(
            ulong peerId,
            NativeRouteBinding binding,
            float now,
            ulong freshNonzeroId,
            out byte[] frame)
        {
            frame = null;
            if (!binding.IsBound || freshNonzeroId == 0UL ||
                !tracker.TryIssueProbe(peerId, now, freshNonzeroId, out uint sequence))
            {
                return false;
            }

            return TryEncodeProbe(binding, sequence, freshNonzeroId, PeerHealthPhase.Gameplay, 0, out frame);
        }

        /// <summary>
        /// This player's loading hold for one peer, announced immediately before
        /// it stops servicing packets. The peer is tracked from here if it was
        /// not yet, so the announcement does not depend on an earlier tick.
        /// </summary>
        public bool TryPrepareLoadingHold(
            ulong peerId,
            NativeRouteBinding binding,
            float now,
            ulong freshNonzeroId,
            out byte[] frame)
        {
            frame = null;
            if (!binding.IsBound || freshNonzeroId == 0UL || !tracker.Begin(peerId, now) ||
                !tracker.TryIssueUrgentProbe(peerId, now, freshNonzeroId, out uint sequence))
            {
                return false;
            }

            return TryEncodeProbe(
                binding, sequence, freshNonzeroId, PeerHealthPhase.LoadingHold, LoadingHoldSeconds, out frame);
        }

        /// <summary>
        /// One inbound frame from an authenticated, admitted lobby member.
        /// <paramref name="answer"/> is the frame to send back for an accepted
        /// probe, and null otherwise. A valid probe creates a bounded, unjudged
        /// sequence record when the sender does not have one; <see cref="Begin"/>
        /// is still required before that peer can affect liveness.
        /// </summary>
        public NativeRouteInbound Accept(
            ulong senderId,
            byte[] data,
            int length,
            NativeRouteBinding binding,
            bool senderNonceKnown,
            ulong knownSenderNonce,
            float now,
            out byte[] answer)
        {
            answer = null;
            if (senderId == 0UL || !binding.IsBound || data == null ||
                length != FrameBytes || length > data.Length ||
                data[0] != (byte)Op.PeerHealthProbe ||
                !PeerHealthProbeCodec.TryRead(data, 1, PeerHealthProbeCodec.BodyBytes, out PeerHealthProbeFrame frame) ||
                !frame.IsBoundTo(binding.LobbyId, binding.SessionEpoch) ||
                (senderNonceKnown && frame.SenderTransportNonce != knownSenderNonce))
            {
                return NativeRouteInbound.Ignored;
            }

            if (frame.Kind == PeerHealthProbeKind.Ack)
            {
                return tracker.ObserveAck(senderId, frame.ProbeId, now, out float _)
                    ? NativeRouteInbound.Answer
                    : NativeRouteInbound.Ignored;
            }

            if (!tracker.IsTracked(senderId))
                tracker.Begin(senderId, now);

            if (tracker.IsTracked(senderId) &&
                !tracker.ObserveProbe(senderId, frame.Sequence, frame.Phase, frame.HoldSeconds, now))
            {
                return NativeRouteInbound.Ignored;
            }

            if (PeerHealthProbeFrame.TryCreateAck(frame, binding.LocalTransportNonce, out PeerHealthProbeFrame ack))
                answer = Encode(ack);
            return NativeRouteInbound.Probe;
        }

        /// <summary>
        /// Judge one peer whose native route has committed through the shared
        /// episode table; pre-commit records are refused. True only for a change,
        /// which the caller reports once.
        /// </summary>
        public bool TryEvaluate(
            PeerLivenessTracker episodes,
            ulong peerId,
            float now,
            out PeerLiveness state,
            out float silenceSeconds,
            out bool outboundOnlyStalled)
        {
            state = PeerLiveness.Live;
            silenceSeconds = 0f;
            outboundOnlyStalled = false;
            if (!judged.Contains(peerId))
                return false;

            return tracker.TryEvaluate(episodes, peerId, now, out state, out silenceSeconds, out outboundOnlyStalled);
        }

        /// <summary>The peer's health right now, for diagnostics. Reading it changes nothing.</summary>
        public NativeHealthSample Sample(ulong peerId, float now) => tracker.Sample(peerId, now);

        /// <summary>
        /// This player observed nobody for a while (a load barrier, a blocking
        /// load, a suspend): every peer gets a fresh window, and probes in flight
        /// are dropped. Sequence numbers and declared holds are kept, so the
        /// peers keep accepting this player's next probes.
        /// </summary>
        public void RestartObservation(float now) => tracker.RestartObservation(now);

        /// <summary>Drop one released peer.</summary>
        public void Forget(ulong peerId)
        {
            tracker.Forget(peerId);
            judged.Remove(peerId);
        }

        /// <summary>Drop every peer, at a session boundary.</summary>
        public void Clear()
        {
            tracker.Clear();
            judged.Clear();
        }

        private static bool TryEncodeProbe(
            NativeRouteBinding binding,
            uint sequence,
            ulong probeId,
            PeerHealthPhase phase,
            byte holdSeconds,
            out byte[] frame)
        {
            frame = null;
            if (!PeerHealthProbeFrame.TryCreateProbe(
                    binding.LobbyId,
                    binding.SessionEpoch,
                    binding.LocalTransportNonce,
                    sequence,
                    probeId,
                    phase,
                    holdSeconds,
                    out PeerHealthProbeFrame probe))
            {
                return false;
            }

            frame = Encode(probe);
            return frame != null;
        }

        private static byte[] Encode(PeerHealthProbeFrame body)
        {
            var frame = new byte[FrameBytes];
            frame[0] = (byte)Op.PeerHealthProbe;
            return PeerHealthProbeCodec.TryWrite(body, frame, 1) ? frame : null;
        }
    }
}
