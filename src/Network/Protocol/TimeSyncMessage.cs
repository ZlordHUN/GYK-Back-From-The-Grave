using System;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Immutable clock sample. Scope IDs are claims; the receiver must still
    /// authenticate the physical host and original application before use.
    /// </summary>
    internal sealed class TimeSyncMessage
    {
        internal ulong LobbyId { get; }
        internal ulong HostSteamId { get; }
        internal ulong SessionEpoch { get; }
        internal uint Sequence { get; }
        internal int Day { get; }
        internal float TimeK { get; }

        private TimeSyncMessage(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
            uint sequence, int day, float timeK)
        {
            LobbyId = lobbyId;
            HostSteamId = hostSteamId;
            SessionEpoch = sessionEpoch;
            Sequence = sequence;
            Day = day;
            TimeK = timeK;
        }

        internal static bool TryCreate(ulong lobbyId, ulong hostSteamId, ulong sessionEpoch,
            uint sequence, int day, float timeK, out TimeSyncMessage message)
        {
            message = null;
            if (!EnsureRecordTypeCoverage() || lobbyId == 0 || hostSteamId == 0 || sessionEpoch == 0 || sequence == 0 ||
                day < 0 || float.IsNaN(timeK) || float.IsInfinity(timeK) || timeK < 0f || timeK > 1f)
                return false;
            message = new TimeSyncMessage(lobbyId, hostSteamId, sessionEpoch, sequence, day, timeK);
            return true;
        }

        internal static bool EnsureRecordTypeCoverage() =>
            StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.TimeSyncMessagePayloadId,
                typeof(TimeSyncMessage));
    }

    /// <summary>
    /// Version one fixed clock body: version, three uint64 scope IDs, uint32
    /// sequence, int32 day, binary32 time. Wake embeds this same body after its
    /// own framing. No native clock operation or float normalization occurs.
    /// </summary>
    internal static class TimeSyncCodec
    {
        internal const byte Version = 1;
        internal const int BodyBytes = 37;
        internal const int FrameBytes = BodyBytes + 1;

        internal static byte[] Write(TimeSyncMessage message)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));
            if (!TimeSyncMessage.EnsureRecordTypeCoverage()) return null;
            using (var writer = new MsgWriter(Op.TimeSync, FrameBytes))
            {
                WriteBody(writer, message);
                return writer.ToArray();
            }
        }

        internal static void WriteBody(MsgWriter writer, TimeSyncMessage message)
        {
            if (writer == null) throw new ArgumentNullException(nameof(writer));
            if (message == null) throw new ArgumentNullException(nameof(message));
            if (!TimeSyncMessage.EnsureRecordTypeCoverage())
                throw new InvalidOperationException("TimeSyncMessage field coverage is unavailable.");
            writer.Write(Version);
            writer.Write(message.LobbyId);
            writer.Write(message.HostSteamId);
            writer.Write(message.SessionEpoch);
            writer.Write(message.Sequence);
            writer.Write(message.Day);
            writer.Write(message.TimeK);
        }

        // MsgReader has consumed its opcode, and an enclosing wake handler has
        // consumed its wake phase. The caller owns outer-opcode authorization.
        internal static bool TryRead(ref MsgReader reader, out TimeSyncMessage message)
        {
            message = null;
            try
            {
                if (reader.Remaining != BodyBytes) return false;
                return TryReadBody(ref reader, out message) && reader.Remaining == 0;
            }
            catch (Exception) { message = null; return false; }
        }

        // A sleep frame carries this body in the middle of its own layout, so the
        // reader must be left at the first byte after it. Trailing bytes are the
        // caller's to refuse. Reads exactly BodyBytes and nothing more.
        internal static bool TryReadBody(ref MsgReader reader, out TimeSyncMessage message)
        {
            message = null;
            if (!TimeSyncMessage.EnsureRecordTypeCoverage()) return false;
            try
            {
                if (reader.Remaining < BodyBytes || reader.ReadByte() != Version) return false;
                ulong lobbyId = reader.ReadUInt64();
                ulong hostSteamId = reader.ReadUInt64();
                ulong sessionEpoch = reader.ReadUInt64();
                uint sequence = reader.ReadUInt32();
                int day = reader.ReadInt32();
                float timeK = reader.ReadFloat();
                return TimeSyncMessage.TryCreate(lobbyId, hostSteamId, sessionEpoch, sequence, day, timeK, out message);
            }
            catch (Exception) { message = null; return false; }
        }
    }

    /// <summary>
    /// Caller-owned application sequence state. Ordinary and wake samples share
    /// a monotonic clock floor, but wake control has its own delivery floor:
    /// a newer ordinary sample must not swallow an earlier unseen wake.
    /// </summary>
    internal sealed class TimeSyncSequenceState
    {
        private uint nextSend = 1;
        private bool sendExhausted;
        internal uint NextSend => nextSend;
        internal uint AcceptedSequence { get; private set; }
        internal uint LastWakeSequence { get; private set; }

        internal bool TryReserveSend(out uint sequence)
        {
            sequence = 0;
            if (sendExhausted) return false;
            sequence = nextSend;
            if (nextSend == uint.MaxValue) sendExhausted = true;
            else nextSend++;
            return true;
        }

        internal bool TryAcceptSample(uint sequence)
        {
            if (sequence == 0 || sequence <= AcceptedSequence) return false;
            AcceptedSequence = sequence;
            return true;
        }

        internal bool TryAcceptWake(uint sequence)
        {
            if (sequence == 0 || sequence <= LastWakeSequence) return false;
            LastWakeSequence = sequence;
            if (sequence > AcceptedSequence) AcceptedSequence = sequence;
            return true;
        }

        internal bool IsLatestSample(uint sequence) => sequence != 0 && sequence == AcceptedSequence;
    }
}
