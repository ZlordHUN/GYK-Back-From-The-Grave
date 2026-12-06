using System;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One session-scoped full snapshot or direct-origin navigation event.
    /// Sequence exists only in the body. These IDs are claimed scope:
    /// receivers must independently authenticate them and the physical sender.
    /// </summary>
    internal sealed class ZoneNavMessage
    {
        private readonly byte[] payload;
        public ulong LobbyId { get; }
        public ulong HostSteamId { get; }
        public ulong Epoch { get; }
        public ulong ActorSteamId { get; }
        public uint Sequence { get; }
        public byte Subtype { get; }

        internal static bool EnsureRecordTypeCoverage() =>
            Ownership.ZoneNavWireProtocolVocabulary.EnsureMessageCoverage();

        internal ZoneNavMessage(ulong lobbyId, ulong hostId, ulong epoch, ulong actorId,
            uint sequence, byte subtype, byte[] body)
        {
            if (!ZoneNavMessageCodec.EnsureWireFieldCoverage(subtype) || body == null)
                throw new InvalidOperationException("ZoneNav message record coverage is unavailable.");
            LobbyId = lobbyId; HostSteamId = hostId; Epoch = epoch; ActorSteamId = actorId;
            Sequence = sequence; Subtype = subtype; payload = (byte[])body.Clone();
        }

        public byte[] CopyPayload() => ZoneNavMessageCodec.EnsureWireFieldCoverage(Subtype)
            ? (byte[])payload.Clone()
            : null;
    }

    /// <summary>
    /// GZNV version one: magic, version, four little-endian ulong scope IDs,
    /// exact int32 body length, then one validated v3 full or v3 event body.
    /// Structural validation does not authenticate peers or certify application.
    /// </summary>
    internal static class ZoneNavMessageCodec
    {
        public const byte Version = 1;
        public const int HeaderBytes = 41;
        public const int MinimumPayloadBytes = HeaderBytes + ZoneNavEventCodec.MinimumPayloadBytes;
        public const int MaxPayloadBytes = HeaderBytes + ZoneNavSnapshotCodec.MaxPayloadBytes;

        internal static bool EnsureWireFieldCoverage(byte subtype)
        {
            if (!ZoneNavMessage.EnsureRecordTypeCoverage()) return false;
            if (subtype == 0) return ZoneNavSnapshotCodec.EnsureWireFieldCoverage();
            return subtype >= 1 && subtype <= 6 && ZoneNavEvent.EnsureRecordTypeCoverage();
        }

        public static bool TryEncode(ulong lobbyId, ulong hostId, ulong epoch, ulong actorId,
            byte[] payload, out byte[] encoded)
        {
            encoded = null;
            if (!ZoneNavMessage.EnsureRecordTypeCoverage() ||
                lobbyId == 0 || hostId == 0 || epoch == 0 || actorId == 0 || payload == null ||
                payload.Length < ZoneNavEventCodec.MinimumPayloadBytes || payload.Length > ZoneNavSnapshotCodec.MaxPayloadBytes) return false;
            if (payload.Length < 2 || !EnsureWireFieldCoverage(payload[1])) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                if (!TryReadBody(frozen, out _, out byte subtype) || (subtype == 0 && actorId != hostId)) return false;
                using (var stream = new MemoryStream(HeaderBytes + frozen.Length))
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write((byte)0x47); writer.Write((byte)0x5a); writer.Write((byte)0x4e); writer.Write((byte)0x56);
                    writer.Write(Version);
                    writer.Write(lobbyId); writer.Write(hostId); writer.Write(epoch); writer.Write(actorId);
                    writer.Write(frozen.Length); writer.Write(frozen); writer.Flush();
                    encoded = stream.ToArray();
                    return true;
                }
            }
            catch (Exception) { encoded = null; return false; }
        }

        public static bool TryDecode(byte[] payload, out ZoneNavMessage result)
        {
            result = null;
            if (!ZoneNavMessage.EnsureRecordTypeCoverage() || payload == null ||
                payload.Length < MinimumPayloadBytes || payload.Length > MaxPayloadBytes) return false;
            if (payload.Length < HeaderBytes + 2 || !EnsureWireFieldCoverage(payload[HeaderBytes + 1])) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                using (var stream = new MemoryStream(frozen, false))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadByte() != 0x47 || reader.ReadByte() != 0x5a ||
                        reader.ReadByte() != 0x4e || reader.ReadByte() != 0x56 || reader.ReadByte() != Version) return false;
                    ulong lobbyId = reader.ReadUInt64(), hostId = reader.ReadUInt64();
                    ulong epoch = reader.ReadUInt64(), actorId = reader.ReadUInt64();
                    if (lobbyId == 0 || hostId == 0 || epoch == 0 || actorId == 0) return false;
                    int length = reader.ReadInt32();
                    if (length < ZoneNavEventCodec.MinimumPayloadBytes || length > ZoneNavSnapshotCodec.MaxPayloadBytes ||
                        length != stream.Length - stream.Position) return false;
                    byte[] body = reader.ReadBytes(length);
                    if (!TryReadBody(body, out uint sequence, out byte subtype) || (subtype == 0 && actorId != hostId)) return false;
                    result = new ZoneNavMessage(lobbyId, hostId, epoch, actorId, sequence, subtype, body);
                    return true;
                }
            }
            catch (Exception) { result = null; return false; }
        }

        private static bool TryReadBody(byte[] body, out uint sequence, out byte subtype)
        {
            sequence = 0; subtype = 0;
            if (body == null || body.Length < 2 || !EnsureWireFieldCoverage(body[1])) return false;
            if (body[1] == 0)
            {
                if (!ZoneNavSnapshotCodec.TryDecode(body, out var snapshot)) return false;
                sequence = snapshot.Sequence;
                return true;
            }
            if (!ZoneNavEventCodec.TryDecode(body, out var navigationEvent)) return false;
            sequence = navigationEvent.Sequence; subtype = navigationEvent.Subtype;
            return true;
        }
    }
}
