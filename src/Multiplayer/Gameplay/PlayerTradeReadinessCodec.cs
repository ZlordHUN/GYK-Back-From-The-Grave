using System;
using System.IO;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Exact, fixed-size protocol-4 readiness frames. Authentication and session
    /// admission belong to the manager; decoded metadata is not item authority.
    /// BinaryReader/Writer use the game's little-endian integer representation.
    /// </summary>
    internal static class PlayerTradeReadinessCodec
    {
        public const byte WireVersion = 1;
        public const int RequestBytes = 22;
        public const int StateBytes = 31;

        internal static bool EnsureRequestFieldCoverage() =>
            PlayerTradeReadinessWireVocabulary.EnsureRequestFieldCoverage();

        internal static bool EnsureStateRecordCoverage() =>
            PlayerTradeReadyState.EnsureRecordTypeCoverage();

        internal static bool EnsureWireFieldCoverage() =>
            EnsureRequestFieldCoverage() && EnsureStateRecordCoverage();

        public static bool TryEncodeRequest(
            ulong sessionId, int sequence, int ownRevision, int partnerRevision,
            bool ready, out byte[] payload)
        {
            payload = null;
            if (!EnsureRequestFieldCoverage() ||
                !IsValidRequest(sessionId, sequence, ownRevision, partnerRevision, ready))
                return false;
            using (var stream = new MemoryStream(RequestBytes))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(WireVersion);
                writer.Write(sessionId);
                writer.Write(sequence);
                writer.Write(ownRevision);
                writer.Write(partnerRevision);
                writer.Write(ready ? (byte)1 : (byte)0);
                payload = stream.ToArray();
                return true;
            }
        }

        public static bool TryDecodeRequest(
            byte[] payload, out ulong sessionId, out int sequence,
            out int ownRevision, out int partnerRevision, out bool ready)
        {
            sessionId = 0;
            sequence = ownRevision = partnerRevision = 0;
            ready = false;
            if (!EnsureRequestFieldCoverage() || payload == null ||
                payload.Length != RequestBytes || payload[0] != WireVersion)
                return false;
            using (var stream = new MemoryStream(payload, false))
            using (var reader = new BinaryReader(stream))
            {
                reader.ReadByte();
                ulong candidateSession = reader.ReadUInt64();
                int candidateSequence = reader.ReadInt32();
                int candidateOwn = reader.ReadInt32();
                int candidatePartner = reader.ReadInt32();
                byte candidateReady = reader.ReadByte();
                if (candidateReady > 1 || !IsValidRequest(
                        candidateSession, candidateSequence, candidateOwn,
                        candidatePartner, candidateReady == 1))
                    return false;
                sessionId = candidateSession;
                sequence = candidateSequence;
                ownRevision = candidateOwn;
                partnerRevision = candidatePartner;
                ready = candidateReady == 1;
                return true;
            }
        }

        public static bool TryEncodeState(PlayerTradeReadyState state, out byte[] payload)
        {
            payload = null;
            if (!EnsureStateRecordCoverage() || state == null)
                return false;
            using (var stream = new MemoryStream(StateBytes))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(WireVersion);
                writer.Write(state.SessionId);
                writer.Write(state.StateVersion);
                writer.Write(state.RequestSequence);
                writer.Write(state.OwnRevision);
                writer.Write(state.PartnerRevision);
                writer.Write(state.OwnReady ? (byte)1 : (byte)0);
                writer.Write(state.PartnerReady ? (byte)1 : (byte)0);
                payload = stream.ToArray();
                return true;
            }
        }

        public static bool TryDecodeState(byte[] payload, out PlayerTradeReadyState state)
        {
            state = null;
            if (!EnsureStateRecordCoverage() || payload == null ||
                payload.Length != StateBytes || payload[0] != WireVersion)
                return false;
            using (var stream = new MemoryStream(payload, false))
            using (var reader = new BinaryReader(stream))
            {
                reader.ReadByte();
                ulong sessionId = reader.ReadUInt64();
                ulong version = reader.ReadUInt64();
                int sequence = reader.ReadInt32();
                int ownRevision = reader.ReadInt32();
                int partnerRevision = reader.ReadInt32();
                byte ownReady = reader.ReadByte();
                byte partnerReady = reader.ReadByte();
                if (ownReady > 1 || partnerReady > 1)
                    return false;
                return PlayerTradeReadyState.TryCreate(
                    sessionId, version, sequence, ownRevision, partnerRevision,
                    ownReady == 1, partnerReady == 1, out state);
            }
        }

        private static bool IsValidRequest(
            ulong sessionId, int sequence, int ownRevision, int partnerRevision, bool ready)
        {
            return sessionId != 0 && sequence > 0 && ownRevision >= 0 &&
                partnerRevision >= 0 && (!ready || (ownRevision > 0 && partnerRevision > 0));
        }
    }
}
