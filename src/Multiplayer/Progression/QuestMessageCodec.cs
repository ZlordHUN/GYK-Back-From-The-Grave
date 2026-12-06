using System;
using System.IO;
using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One session-scoped full snapshot or direct-origin quest event. The sole
    /// sequence remains inside its legacy body and fences both kinds together.
    /// IDs identify the claimed scope; the receiver must authenticate that scope
    /// and require ActorSteamId to equal the actual Steam sender.
    /// </summary>
    internal sealed class QuestMessage
    {
        private readonly byte[] payload;
        public ulong LobbyId { get; }
        public ulong HostSteamId { get; }
        public ulong Epoch { get; }
        public ulong ActorSteamId { get; }
        public uint Sequence { get; }
        public byte Subtype { get; }

        internal QuestMessage(ulong lobbyId, ulong hostId, ulong epoch, ulong actorId,
            uint sequence, byte subtype, byte[] body)
        {
            LobbyId = lobbyId; HostSteamId = hostId; Epoch = epoch; ActorSteamId = actorId;
            Sequence = sequence; Subtype = subtype; payload = (byte[])body.Clone();
        }

        public byte[] CopyPayload() => QuestMessageCodec.EnsureWireFieldCoverage()
            ? (byte[])payload.Clone() : null;
    }

    /// <summary>
    /// GQST version one: magic, version, four little-endian ulong scope IDs,
    /// exact int32 body length, then one strictly validated version-one body.
    /// This does not authenticate peers or certify native application.
    /// </summary>
    internal static class QuestMessageCodec
    {
        public const byte Version = 1;
        public const int HeaderBytes = 41;
        public const int MinimumPayloadBytes = HeaderBytes + QuestEventCodec.MinimumPayloadBytes;
        public const int MaxPayloadBytes = HeaderBytes + QuestSnapshotCodec.MaxPayloadBytes;

        public static bool EnsureWireFieldCoverage() =>
            QuestMessageWireVocabulary.EnsureAllCoverage() &&
            QuestSnapshotCodec.EnsureWireFieldCoverage();

        public static bool TryEncode(ulong lobbyId, ulong hostId, ulong epoch, ulong actorId,
            byte[] payload, out byte[] encoded)
        {
            encoded = null;
            if (!EnsureWireFieldCoverage() || lobbyId == 0 || hostId == 0 || epoch == 0 || actorId == 0 || payload == null ||
                payload.Length < QuestEventCodec.MinimumPayloadBytes || payload.Length > QuestSnapshotCodec.MaxPayloadBytes) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                if (!TryReadBody(frozen, out _, out byte subtype) || (subtype == 0 && actorId != hostId)) return false;
                using (var stream = new MemoryStream(HeaderBytes + frozen.Length))
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write((byte)0x47); writer.Write((byte)0x51); writer.Write((byte)0x53); writer.Write((byte)0x54);
                    writer.Write(Version);
                    writer.Write(lobbyId); writer.Write(hostId); writer.Write(epoch); writer.Write(actorId);
                    writer.Write(frozen.Length); writer.Write(frozen); writer.Flush();
                    byte[] candidate = stream.ToArray();
                    if (!EnsureWireFieldCoverage()) return false;
                    encoded = candidate;
                    return true;
                }
            }
            catch (Exception) { encoded = null; return false; }
        }

        public static bool TryDecode(byte[] payload, out QuestMessage result)
        {
            result = null;
            if (!EnsureWireFieldCoverage() || payload == null || payload.Length < MinimumPayloadBytes || payload.Length > MaxPayloadBytes) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                using (var stream = new MemoryStream(frozen, false))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadByte() != 0x47 || reader.ReadByte() != 0x51 ||
                        reader.ReadByte() != 0x53 || reader.ReadByte() != 0x54 || reader.ReadByte() != Version) return false;
                    ulong lobbyId = reader.ReadUInt64(), hostId = reader.ReadUInt64();
                    ulong epoch = reader.ReadUInt64(), actorId = reader.ReadUInt64();
                    if (lobbyId == 0 || hostId == 0 || epoch == 0 || actorId == 0) return false;
                    int length = reader.ReadInt32();
                    if (length < QuestEventCodec.MinimumPayloadBytes || length > QuestSnapshotCodec.MaxPayloadBytes ||
                        length != stream.Length - stream.Position) return false;
                    byte[] body = reader.ReadBytes(length);
                    if (!TryReadBody(body, out uint sequence, out byte subtype) || (subtype == 0 && actorId != hostId)) return false;
                    var candidate = new QuestMessage(lobbyId, hostId, epoch, actorId, sequence, subtype, body);
                    if (!EnsureWireFieldCoverage()) return false;
                    result = candidate;
                    return true;
                }
            }
            catch (Exception) { result = null; return false; }
        }

        private static bool TryReadBody(byte[] body, out uint sequence, out byte subtype)
        {
            sequence = 0; subtype = 0;
            if (body.Length < 2) return false;
            if (body[1] == 0)
            {
                if (!QuestSnapshotCodec.TryDecode(body, out var snapshot)) return false;
                sequence = snapshot.Sequence;
                return true;
            }
            if (!QuestEventCodec.TryDecode(body, out var questEvent)) return false;
            sequence = questEvent.Sequence; subtype = questEvent.Subtype;
            return true;
        }
    }
}
