using System;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer.Operations
{
    /// <summary>
    /// The heads query (decision Z): a small member-to-host frame on opcode 130
    /// that asks for the sender's own heads notice again. It closes the gap
    /// where the host's admission notice reaches a client whose heads store has
    /// not begun yet, so the notice is refused and never resent.
    ///
    /// Frame, little-endian, consumed exactly, 18 bytes:
    /// <list type="table">
    /// <item><term>0, 1 byte</term><description>frame version, 1</description></item>
    /// <item><term>1, 1 byte</term><description>frame kind, <see cref="HostCommandContract.HeadsQueryFrameKind"/> (4)</description></item>
    /// <item><term>2, 8 bytes</term><description>the member's actor Steam ID</description></item>
    /// <item><term>10, 8 bytes</term><description>the member's session epoch</description></item>
    /// </list>
    /// The message is the opcode 130 byte then that frame: 19 bytes. A query
    /// has no operation ID, takes no heads and changes no head.
    /// </summary>
    public static class HostCommandHeadsQuery
    {
        public const int FrameBytes = 1 + 1 + 8 + 8;
        public const int MessageBytes = 1 + FrameBytes;

        /// <summary>
        /// The client asks again no sooner than this after its last query: three
        /// seconds, in the 100-nanosecond ticks the callers pass.
        /// </summary>
        public const long QueryIntervalTicks = 3L * 10000000L;

        /// <summary>
        /// The host answers at most this many queries from one member in each
        /// window. A client that asks every <see cref="QueryIntervalTicks"/>
        /// fits, with one spare, and a faster client is refused.
        /// </summary>
        public const int MaximumAnswersPerWindow = 4;

        /// <summary>The host's answer window: ten seconds, in ticks.</summary>
        public const long AnswerWindowTicks = 10L * 10000000L;

        /// <summary>
        /// True when a request-frame (opcode 130 with the opcode byte removed) is
        /// a heads query by its version and kind bytes. It says nothing about the
        /// rest of the frame; <see cref="TryDecodeFrame"/> checks that.
        /// </summary>
        public static bool IsHeadsQueryFrame(byte[] frame)
        {
            return frame != null && frame.Length >= 2 &&
                   frame[0] == HostCommandContract.FrameVersion &&
                   frame[1] == HostCommandContract.HeadsQueryFrameKind;
        }

        /// <summary>Build the opcode 130 message for one query. Zero identities are refused.</summary>
        public static bool TryEncodeMessage(ulong actorSteamId, ulong sessionEpoch, out byte[] message)
        {
            message = null;
            if (actorSteamId == 0UL || sessionEpoch == 0UL)
                return false;

            message = new byte[MessageBytes];
            message[0] = (byte)Op.HostCommandRequest;
            message[1] = HostCommandContract.FrameVersion;
            message[2] = HostCommandContract.HeadsQueryFrameKind;
            WriteUInt64(message, 3, actorSteamId);
            WriteUInt64(message, 11, sessionEpoch);
            return true;
        }

        /// <summary>
        /// Decode one query frame, the opcode byte already removed. The length
        /// must be exactly <see cref="FrameBytes"/>, the version and kind must
        /// match, and both identities must be nonzero.
        /// </summary>
        public static bool TryDecodeFrame(byte[] frame, out ulong actorSteamId, out ulong sessionEpoch)
        {
            actorSteamId = 0UL;
            sessionEpoch = 0UL;
            if (!IsHeadsQueryFrame(frame) || frame.Length != FrameBytes)
                return false;

            actorSteamId = ReadUInt64(frame, 2);
            sessionEpoch = ReadUInt64(frame, 10);
            return actorSteamId != 0UL && sessionEpoch != 0UL;
        }

        private static void WriteUInt64(byte[] buffer, int offset, ulong value)
        {
            for (int index = 0; index < 8; index++)
                buffer[offset + index] = unchecked((byte)(value >> (8 * index)));
        }

        private static ulong ReadUInt64(byte[] buffer, int offset)
        {
            ulong value = 0UL;
            for (int index = 0; index < 8; index++)
                value |= (ulong)buffer[offset + index] << (8 * index);
            return value;
        }
    }

    /// <summary>
    /// Why the host answered, or did not answer, one heads query. Only
    /// <see cref="Answered"/> produces a message.
    /// </summary>
    public enum HostCommandHeadsQueryOutcome : byte
    {
        None = 0,

        /// <summary>The query is well formed for this member and epoch, and the member is within its budget.</summary>
        Answered,

        /// <summary>Malformed, or naming another actor or a stale epoch. Nothing is answered or counted.</summary>
        Refused,

        /// <summary>Valid, but the member has used its budget for the window. Nothing is answered.</summary>
        RateLimited
    }

    /// <summary>
    /// The host's answer to heads queries. It checks a query against the
    /// transport sender and the current epoch before it counts anything, then
    /// charges one per-member window and encodes that member's heads notice,
    /// the same record and message the admission sends. It never dispatches a
    /// command and never changes a head.
    ///
    /// The per-member window is a <see cref="HostCommandRateLimiter"/> that
    /// the composition owns and releases with the peer. It is not a command
    /// budget and is not shared with the dispatcher.
    /// </summary>
    public sealed class HostCommandHeadsQueryAnswerer
    {
        private readonly Func<byte[]> encodeRecord;
        private readonly HostCommandRateLimiter limiter;

        /// <param name="encodeRecord">The ledger's heads notice record, as it stands now.</param>
        /// <param name="limiter">The per-member answer window.</param>
        public HostCommandHeadsQueryAnswerer(Func<byte[]> encodeRecord, HostCommandRateLimiter limiter)
        {
            this.encodeRecord = encodeRecord ?? throw new ArgumentNullException(nameof(encodeRecord));
            this.limiter = limiter ?? throw new ArgumentNullException(nameof(limiter));
        }

        /// <summary>
        /// Answer one query frame from the transport sender. The sender must be
        /// the actor the frame names, the frame must name the current epoch, and
        /// the sender must be within its window. On success message is the
        /// opcode 131 heads notice for that sender.
        /// </summary>
        public HostCommandHeadsQueryOutcome TryAnswer(
            ulong senderSteamId,
            byte[] frame,
            ulong currentSessionEpoch,
            long nowTicks,
            out byte[] message)
        {
            message = null;
            if (senderSteamId == 0UL || currentSessionEpoch == 0UL)
                return HostCommandHeadsQueryOutcome.Refused;
            if (!HostCommandHeadsQuery.TryDecodeFrame(frame, out ulong actor, out ulong epoch))
                return HostCommandHeadsQueryOutcome.Refused;
            if (actor != senderSteamId || epoch != currentSessionEpoch)
                return HostCommandHeadsQueryOutcome.Refused;

            byte[] record = encodeRecord();
            if (record == null ||
                !HostCommandMessageCodec.TryEncodeHeadsNotice(record, out byte[] notice,
                    out ActorOperationHeadsNoticeFailure _))
            {
                return HostCommandHeadsQueryOutcome.Refused;
            }

            if (!limiter.TryAdmit(senderSteamId, nowTicks))
                return HostCommandHeadsQueryOutcome.RateLimited;

            message = notice;
            return HostCommandHeadsQueryOutcome.Answered;
        }

        /// <summary>A departed member's window goes with it.</summary>
        public void Forget(ulong steamId)
        {
            limiter.Forget(steamId);
        }
    }
}
