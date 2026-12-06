using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>Which half of the probe exchange a frame is. Wire values.</summary>
    public enum PeerHealthProbeKind : byte
    {
        /// <summary>A question: "answer this identifier".</summary>
        Probe = 0,

        /// <summary>The answer: the probe's identifier and sequence, echoed.</summary>
        Ack = 1
    }

    /// <summary>
    /// Why a probe frame was refused. A bounded reason, so a diagnostic can name
    /// the rule that failed without repeating anything the peer wrote.
    /// </summary>
    public enum PeerHealthProbeCodecFailure : byte
    {
        None = 0,
        MissingBuffer = 1,
        WrongLength = 2,
        UnsupportedVersion = 3,
        UnknownKind = 4,
        UnknownPhase = 5,
        InvalidDeclaration = 6,
        ReservedNotZero = 7,
        MissingLobby = 8,
        MissingSessionEpoch = 9,
        MissingSequence = 10,
        MissingProbeId = 11
    }

    /// <summary>
    /// One health probe or its answer. A frame only exists in a valid form: the
    /// factories and the decoder apply the same rules, and the default value is
    /// invalid, so a caller can never hold a half-checked frame.
    ///
    /// The frame binds itself to a session by carrying the lobby and the session
    /// epoch; a receiver compares both with its own binding before the frame
    /// reaches any state. The sender is not a field: it is whoever the platform
    /// authenticated as the origin of the packet. What makes an answer
    /// trustworthy on top of that is the echo of an identifier that only the
    /// prober knew, which the probe tracker checks.
    /// </summary>
    public readonly struct PeerHealthProbeFrame
    {
        private PeerHealthProbeFrame(
            PeerHealthProbeKind kind,
            PeerHealthPhase phase,
            byte holdSeconds,
            ulong lobbyId,
            ulong sessionEpoch,
            ulong senderTransportNonce,
            uint sequence,
            ulong probeId)
        {
            Kind = kind;
            Phase = phase;
            HoldSeconds = holdSeconds;
            LobbyId = lobbyId;
            SessionEpoch = sessionEpoch;
            SenderTransportNonce = senderTransportNonce;
            Sequence = sequence;
            ProbeId = probeId;
        }

        public PeerHealthProbeKind Kind { get; }

        /// <summary>What the prober says about itself. Always ordinary play on an answer.</summary>
        public PeerHealthPhase Phase { get; }

        /// <summary>Declared hold length; non-zero only on a loading-hold probe.</summary>
        public byte HoldSeconds { get; }

        public ulong LobbyId { get; }
        public ulong SessionEpoch { get; }

        /// <summary>
        /// The sender's reliable-transport nonce, or zero when it has none. A
        /// receiver that has bound a nonce for the sender can require the two to
        /// agree, which ties the probe to one process lifetime.
        /// </summary>
        public ulong SenderTransportNonce { get; }

        /// <summary>The prober's per-peer counter; an answer echoes it.</summary>
        public uint Sequence { get; }

        /// <summary>The prober's fresh identifier; an answer echoes it.</summary>
        public ulong ProbeId { get; }

        /// <summary>False only for the default value.</summary>
        public bool IsValid =>
            PeerHealthProbeCodec.Validate(
                Kind, Phase, HoldSeconds, LobbyId, SessionEpoch, Sequence, ProbeId) ==
            PeerHealthProbeCodecFailure.None;

        /// <summary>
        /// Whether the frame belongs to exactly this lobby and session epoch. An
        /// unbound receiver (either value zero) matches nothing.
        /// </summary>
        public bool IsBoundTo(ulong lobbyId, ulong sessionEpoch)
        {
            return IsValid && lobbyId != 0UL && sessionEpoch != 0UL &&
                LobbyId == lobbyId && SessionEpoch == sessionEpoch;
        }

        public static bool TryCreateProbe(
            ulong lobbyId,
            ulong sessionEpoch,
            ulong senderTransportNonce,
            uint sequence,
            ulong probeId,
            PeerHealthPhase phase,
            byte holdSeconds,
            out PeerHealthProbeFrame frame)
        {
            return TryCreate(
                PeerHealthProbeKind.Probe,
                phase,
                holdSeconds,
                lobbyId,
                sessionEpoch,
                senderTransportNonce,
                sequence,
                probeId,
                out frame,
                out PeerHealthProbeCodecFailure _);
        }

        /// <summary>
        /// The answer to a probe: the same session, sequence and identifier, with
        /// the answering side's own transport nonce. An answer declares nothing
        /// about the answering side, so it carries no phase and no hold.
        /// </summary>
        public static bool TryCreateAck(
            PeerHealthProbeFrame probe,
            ulong senderTransportNonce,
            out PeerHealthProbeFrame ack)
        {
            ack = default(PeerHealthProbeFrame);
            if (!probe.IsValid || probe.Kind != PeerHealthProbeKind.Probe)
                return false;

            return TryCreate(
                PeerHealthProbeKind.Ack,
                PeerHealthPhase.Gameplay,
                0,
                probe.LobbyId,
                probe.SessionEpoch,
                senderTransportNonce,
                probe.Sequence,
                probe.ProbeId,
                out ack,
                out PeerHealthProbeCodecFailure _);
        }

        internal static bool TryCreate(
            PeerHealthProbeKind kind,
            PeerHealthPhase phase,
            byte holdSeconds,
            ulong lobbyId,
            ulong sessionEpoch,
            ulong senderTransportNonce,
            uint sequence,
            ulong probeId,
            out PeerHealthProbeFrame frame,
            out PeerHealthProbeCodecFailure failure)
        {
            frame = default(PeerHealthProbeFrame);
            failure = PeerHealthProbeCodec.Validate(
                kind, phase, holdSeconds, lobbyId, sessionEpoch, sequence, probeId);
            if (failure != PeerHealthProbeCodecFailure.None)
                return false;

            frame = new PeerHealthProbeFrame(
                kind,
                phase,
                holdSeconds,
                lobbyId,
                sessionEpoch,
                senderTransportNonce,
                sequence,
                probeId);
            return true;
        }
    }

    /// <summary>
    /// The fixed binary body of a health probe, as it follows its message tag
    /// (opcode 128 since protocol revision 57, which the transport writes
    /// before the body). The layout was fixed before anything sent it, so the
    /// sending code could not invent a looser one.
    ///
    /// Little-endian, exactly <see cref="BodyBytes"/> bytes:
    /// version (1), kind (1), phase (1), hold seconds (1), reserved (3, zero),
    /// lobby (8), session epoch (8), sender transport nonce (8), sequence (4),
    /// probe identifier (8).
    ///
    /// The body is consumed exactly. A shorter or longer body, another version,
    /// an undeclared kind or phase, a non-zero reserved byte, a zero lobby,
    /// epoch, sequence or identifier, and a hold length anywhere but on a
    /// loading-hold probe are each refused before a frame exists. Every
    /// accepted body therefore re-encodes to the same bytes: there is one
    /// encoding per frame and nothing a receiver silently ignores.
    ///
    /// Like the other protocol codecs this works on byte arrays only and has no
    /// dependency on a transport, so it is tested without the game.
    /// </summary>
    public static class PeerHealthProbeCodec
    {
        public const byte Version = 1;

        /// <summary>Exact body length, excluding the message tag that precedes it.</summary>
        public const int BodyBytes = 43;

        private const int VersionOffset = 0;
        private const int KindOffset = 1;
        private const int PhaseOffset = 2;
        private const int HoldOffset = 3;
        private const int ReservedOffset = 4;
        private const int ReservedBytes = 3;
        private const int LobbyOffset = 7;
        private const int EpochOffset = 15;
        private const int NonceOffset = 23;
        private const int SequenceOffset = 31;
        private const int ProbeIdOffset = 35;

        /// <summary>
        /// The rules every frame satisfies, in the order a decoder reports them.
        /// One function for the factories, the encoder and the decoder, so the
        /// three can never disagree about what a valid frame is.
        /// </summary>
        public static PeerHealthProbeCodecFailure Validate(
            PeerHealthProbeKind kind,
            PeerHealthPhase phase,
            byte holdSeconds,
            ulong lobbyId,
            ulong sessionEpoch,
            uint sequence,
            ulong probeId)
        {
            PeerHealthProbeCodecFailure failure = ValidateDeclaration(kind, phase, holdSeconds);
            return failure != PeerHealthProbeCodecFailure.None
                ? failure
                : ValidateIdentity(lobbyId, sessionEpoch, sequence, probeId);
        }

        private static PeerHealthProbeCodecFailure ValidateDeclaration(
            PeerHealthProbeKind kind,
            PeerHealthPhase phase,
            byte holdSeconds)
        {
            if (kind != PeerHealthProbeKind.Probe && kind != PeerHealthProbeKind.Ack)
                return PeerHealthProbeCodecFailure.UnknownKind;
            if (!NativeFallbackHealthPolicy.IsKnownPhase(phase))
                return PeerHealthProbeCodecFailure.UnknownPhase;

            // Only a probe declares anything about its sender.
            bool coherent = kind == PeerHealthProbeKind.Ack
                ? phase == PeerHealthPhase.Gameplay && holdSeconds == 0
                : NativeFallbackHealthPolicy.IsValidDeclaration(phase, holdSeconds);
            return coherent
                ? PeerHealthProbeCodecFailure.None
                : PeerHealthProbeCodecFailure.InvalidDeclaration;
        }

        private static PeerHealthProbeCodecFailure ValidateIdentity(
            ulong lobbyId,
            ulong sessionEpoch,
            uint sequence,
            ulong probeId)
        {
            if (lobbyId == 0UL)
                return PeerHealthProbeCodecFailure.MissingLobby;
            if (sessionEpoch == 0UL)
                return PeerHealthProbeCodecFailure.MissingSessionEpoch;
            if (sequence == 0U)
                return PeerHealthProbeCodecFailure.MissingSequence;
            if (probeId == 0UL)
                return PeerHealthProbeCodecFailure.MissingProbeId;
            return PeerHealthProbeCodecFailure.None;
        }

        /// <summary>Encode into a new array of exactly <see cref="BodyBytes"/> bytes.</summary>
        public static bool TryWrite(PeerHealthProbeFrame frame, out byte[] body)
        {
            body = null;
            if (!frame.IsValid)
                return false;

            var encoded = new byte[BodyBytes];
            WriteBody(frame, encoded, 0);
            body = encoded;
            return true;
        }

        /// <summary>
        /// Encode at an offset of a caller-owned buffer, for a body that follows
        /// a message tag. Exactly <see cref="BodyBytes"/> bytes are written, and
        /// nothing is written unless the whole body fits and the frame is valid.
        /// </summary>
        public static bool TryWrite(PeerHealthProbeFrame frame, byte[] destination, int offset)
        {
            if (!frame.IsValid || destination == null || offset < 0 ||
                destination.Length - offset < BodyBytes)
            {
                return false;
            }

            WriteBody(frame, destination, offset);
            return true;
        }

        public static bool TryRead(byte[] source, int offset, int count, out PeerHealthProbeFrame frame)
        {
            return TryRead(source, offset, count, out frame, out PeerHealthProbeCodecFailure _);
        }

        /// <summary>
        /// Decode a body that occupies exactly <paramref name="count"/> bytes at
        /// <paramref name="offset"/>. On refusal the frame is the invalid default
        /// and the failure names the first rule that did not hold.
        /// </summary>
        public static bool TryRead(
            byte[] source,
            int offset,
            int count,
            out PeerHealthProbeFrame frame,
            out PeerHealthProbeCodecFailure failure)
        {
            frame = default(PeerHealthProbeFrame);
            if (source == null)
            {
                failure = PeerHealthProbeCodecFailure.MissingBuffer;
                return false;
            }

            if (count != BodyBytes || offset < 0 || source.Length - offset < count)
            {
                failure = PeerHealthProbeCodecFailure.WrongLength;
                return false;
            }

            if (source[offset + VersionOffset] != Version)
            {
                failure = PeerHealthProbeCodecFailure.UnsupportedVersion;
                return false;
            }

            var kind = (PeerHealthProbeKind)source[offset + KindOffset];
            var phase = (PeerHealthPhase)source[offset + PhaseOffset];
            byte holdSeconds = source[offset + HoldOffset];
            failure = ValidateDeclaration(kind, phase, holdSeconds);
            if (failure != PeerHealthProbeCodecFailure.None)
                return false;

            for (int i = 0; i < ReservedBytes; i++)
            {
                if (source[offset + ReservedOffset + i] != 0)
                {
                    failure = PeerHealthProbeCodecFailure.ReservedNotZero;
                    return false;
                }
            }

            return PeerHealthProbeFrame.TryCreate(
                kind,
                phase,
                holdSeconds,
                ReadUInt64(source, offset + LobbyOffset),
                ReadUInt64(source, offset + EpochOffset),
                ReadUInt64(source, offset + NonceOffset),
                ReadUInt32(source, offset + SequenceOffset),
                ReadUInt64(source, offset + ProbeIdOffset),
                out frame,
                out failure);
        }

        /// <summary>A fixed phrase per refusal, safe to log because it echoes no input.</summary>
        public static string DescribeFailure(PeerHealthProbeCodecFailure failure)
        {
            switch (failure)
            {
                case PeerHealthProbeCodecFailure.None:
                    return "accepted";
                case PeerHealthProbeCodecFailure.MissingBuffer:
                    return "no body";
                case PeerHealthProbeCodecFailure.WrongLength:
                    return "body is not exactly the probe length";
                case PeerHealthProbeCodecFailure.UnsupportedVersion:
                    return "unsupported probe version";
                case PeerHealthProbeCodecFailure.UnknownKind:
                    return "undeclared probe kind";
                case PeerHealthProbeCodecFailure.UnknownPhase:
                    return "undeclared peer phase";
                case PeerHealthProbeCodecFailure.InvalidDeclaration:
                    return "phase and hold length do not fit the probe kind";
                case PeerHealthProbeCodecFailure.ReservedNotZero:
                    return "reserved bytes are not zero";
                case PeerHealthProbeCodecFailure.MissingLobby:
                    return "no lobby";
                case PeerHealthProbeCodecFailure.MissingSessionEpoch:
                    return "no session epoch";
                case PeerHealthProbeCodecFailure.MissingSequence:
                    return "no sequence";
                case PeerHealthProbeCodecFailure.MissingProbeId:
                    return "no probe identifier";
                default:
                    return "unknown refusal";
            }
        }

        private static void WriteBody(PeerHealthProbeFrame frame, byte[] destination, int offset)
        {
            destination[offset + VersionOffset] = Version;
            destination[offset + KindOffset] = (byte)frame.Kind;
            destination[offset + PhaseOffset] = (byte)frame.Phase;
            destination[offset + HoldOffset] = frame.HoldSeconds;
            for (int i = 0; i < ReservedBytes; i++)
                destination[offset + ReservedOffset + i] = 0;
            WriteUInt64(destination, offset + LobbyOffset, frame.LobbyId);
            WriteUInt64(destination, offset + EpochOffset, frame.SessionEpoch);
            WriteUInt64(destination, offset + NonceOffset, frame.SenderTransportNonce);
            WriteUInt32(destination, offset + SequenceOffset, frame.Sequence);
            WriteUInt64(destination, offset + ProbeIdOffset, frame.ProbeId);
        }

        private static void WriteUInt32(byte[] destination, int offset, uint value)
        {
            for (int i = 0; i < 4; i++)
                destination[offset + i] = (byte)(value >> (8 * i));
        }

        private static void WriteUInt64(byte[] destination, int offset, ulong value)
        {
            for (int i = 0; i < 8; i++)
                destination[offset + i] = (byte)(value >> (8 * i));
        }

        private static uint ReadUInt32(byte[] source, int offset)
        {
            uint value = 0U;
            for (int i = 0; i < 4; i++)
                value |= (uint)source[offset + i] << (8 * i);
            return value;
        }

        private static ulong ReadUInt64(byte[] source, int offset)
        {
            ulong value = 0UL;
            for (int i = 0; i < 8; i++)
                value |= (ulong)source[offset + i] << (8 * i);
            return value;
        }
    }
}
