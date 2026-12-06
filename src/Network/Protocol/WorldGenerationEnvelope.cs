using System;
using System.IO;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Immutable, bounded envelope retaining the original application bytes
    /// until a final session and active-world-generation check.
    /// </summary>
    public sealed class WorldGenerationEnvelope
    {
        private readonly byte[] payload;

        internal WorldGenerationEnvelope(ulong lobbyId, ulong hostSteamId,
            ulong sessionEpoch, ulong worldGenerationId, ulong senderNonce, byte[] payload)
        {
            LobbyId = lobbyId;
            HostSteamId = hostSteamId;
            SessionEpoch = sessionEpoch;
            WorldGenerationId = worldGenerationId;
            SenderNonce = senderNonce;
            this.payload = (byte[])payload.Clone();
        }

        public ulong LobbyId { get; }
        public ulong HostSteamId { get; }
        public ulong SessionEpoch { get; }
        public ulong WorldGenerationId { get; }

        /// <summary>
        /// The sender's transport nonce, which names its process lifetime in the
        /// lobby, or zero when the sender named none. The lobby, host, epoch and
        /// generation are the same for every incarnation of a member that leaves
        /// and comes back within one session; this is what tells them apart.
        /// </summary>
        public ulong SenderNonce { get; }

        public Op InnerOp => payload.Length == 0 ? (Op)0 : (Op)payload[0];
        public int PayloadLength => payload.Length;
        public byte[] CopyPayload() => (byte[])payload.Clone();

        public bool MatchesSession(ActorOperationSessionBinding session) =>
            session != null && LobbyId == session.LobbyId &&
            HostSteamId == session.HostSteamId && SessionEpoch == session.Epoch &&
            WorldGenerationId != 0UL;
    }

    /// <summary>
    /// Strict RNET-independent application framing. The wrapper is never a
    /// dispatch target and cannot contain control, retired, unknown, or nested
    /// messages.
    /// </summary>
    public static class WorldGenerationEnvelopeCodec
    {
        /// <summary>
        /// Version 2 (protocol revision 58) adds the sender's transport nonce
        /// after the world generation.
        /// </summary>
        public const byte Version = 2;

        /// <summary>
        /// Wrapper opcode, version, lobby, host, session epoch, world generation,
        /// sender nonce and the inner length.
        /// </summary>
        public const int FixedHeaderBytes = 1 + 1 + 5 * sizeof(ulong) + sizeof(int);
        public const int MaxEnvelopeBytes =
            WorldApplicationTransportLimits.MaxReliableMessageBytes;
        public const int MaxInnerMessageBytes = MaxEnvelopeBytes - FixedHeaderBytes;

        public static byte[] Wrap(ActorOperationSessionBinding session,
            ulong worldGenerationId, byte[] innerMessage)
        {
            if (!TryWrap(session, worldGenerationId, innerMessage, out byte[] framed))
                return null;
            return framed;
        }

        /// <summary>
        /// An envelope that names no sender nonce. The transport always names its
        /// own (<see cref="TryWrap(ActorOperationSessionBinding, ulong, ulong, byte[], out byte[])"/>);
        /// a receiver cannot judge this one by incarnation.
        /// </summary>
        public static bool TryWrap(ActorOperationSessionBinding session,
            ulong worldGenerationId, byte[] innerMessage, out byte[] framed)
        {
            return TryWrap(session, worldGenerationId, 0UL, innerMessage, out framed);
        }

        public static bool TryWrap(ActorOperationSessionBinding session,
            ulong worldGenerationId, ulong senderNonce, byte[] innerMessage, out byte[] framed)
        {
            framed = null;
            if (!IsValidSession(session) || worldGenerationId == 0UL ||
                !IsValidInnerMessage(innerMessage))
                return false;

            int length = FixedHeaderBytes + innerMessage.Length;
            using (var writer = new MsgWriter(Op.WorldGenerationEnvelope, length))
            {
                writer.Write(Version);
                writer.Write(session.LobbyId);
                writer.Write(session.HostSteamId);
                writer.Write(session.Epoch);
                writer.Write(worldGenerationId);
                writer.Write(senderNonce);
                writer.Write(innerMessage.Length);
                writer.WriteRaw(innerMessage);
                byte[] candidate = writer.ToArray();
                if (candidate.Length != length || candidate.Length > MaxEnvelopeBytes)
                    return false;
                framed = candidate;
                return true;
            }
        }

        public static bool TryRead(byte[] data, int length,
            out WorldGenerationEnvelope envelope)
        {
            envelope = null;
            if (data == null || length < FixedHeaderBytes + 1 ||
                length > data.Length || length > MaxEnvelopeBytes)
                return false;

            try
            {
                var reader = new MsgReader(data, length);
                if (reader.Op != Op.WorldGenerationEnvelope ||
                    reader.ReadByte() != Version)
                    return false;

                ulong lobby = reader.ReadUInt64();
                ulong host = reader.ReadUInt64();
                ulong epoch = reader.ReadUInt64();
                ulong generation = reader.ReadUInt64();
                ulong senderNonce = reader.ReadUInt64();
                int innerLength = reader.ReadInt32();
                if (lobby == 0UL || host == 0UL || epoch == 0UL ||
                    generation == 0UL || innerLength == 0 ||
                    innerLength != reader.Remaining ||
                    innerLength > MaxInnerMessageBytes)
                    return false;

                byte[] inner = reader.ReadRawBytes(innerLength);
                if (inner.Length != innerLength || reader.Remaining != 0 ||
                    !IsValidInnerMessage(inner))
                    return false;

                envelope = new WorldGenerationEnvelope(lobby, host, epoch,
                    generation, senderNonce, inner);
                return true;
            }
            catch (IOException) { return false; }
            catch (ArgumentException) { return false; }
        }

        private static bool IsValidSession(ActorOperationSessionBinding session) =>
            session != null && session.LobbyId != 0UL &&
            session.HostSteamId != 0UL && session.Epoch != 0UL &&
            session.LocalActorSteamId != 0UL;

        private static bool IsValidInnerMessage(byte[] message)
        {
            return message != null && message.Length > 0 &&
                message.Length <= MaxInnerMessageBytes &&
                BinaryProtocolExtensions.IsBinaryMessage(message, message.Length) &&
                message[0] != (byte)Op.WorldGenerationEnvelope &&
                WorldMessageScopePolicy.IsWorldGenerationMessage((Op)message[0]);
        }
    }
}
