using System;
using System.IO;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Claimed application scope; transport must authenticate the physical sender and live session.</summary>
    internal sealed class CraftMessage
    {
        private readonly byte[] payload;
        public ulong LobbyId { get; }
        public ulong HostSteamId { get; }
        public ulong Epoch { get; }
        public ulong ActorSteamId { get; }
        public uint Sequence { get; }
        public byte Subtype { get; }

        internal CraftMessage(ulong lobbyId, ulong hostId, ulong epoch, ulong actorId,
            uint sequence, byte subtype, byte[] body)
        {
            if (!CraftMessageCodec.EnsureWireFieldCoverage())
                throw new InvalidOperationException("Craft message record coverage is unavailable.");
            LobbyId = lobbyId; HostSteamId = hostId; Epoch = epoch; ActorSteamId = actorId;
            Sequence = sequence; Subtype = subtype; payload = (byte[])body.Clone();
        }

        public byte[] CopyPayload() => CraftMessageCodec.EnsureWireFieldCoverage()
            ? (byte[])payload.Clone()
            : null;
    }

    /// <summary>
    /// GCRF v1: magic/version, four little-endian ulong scope IDs, exact int32
    /// body length, and one completely validated v4 snapshot, event or settlement body.
    /// Snapshots remain bidirectional; lease/completion events retain their directions;
    /// the four settlement subtypes (6 to 9, Phase A A13e) take theirs from the lane's policy rows.
    /// </summary>
    internal static class CraftMessageCodec
    {
        public const byte Version = 1;
        public const int HeaderBytes = 41;
        public const int MinimumPayloadBytes = HeaderBytes + CraftSnapshotCodec.MinimumPayloadBytes;
        public const int MaxPayloadBytes = HeaderBytes + CraftSnapshotCodec.MaxPayloadBytes;
        // The live craft lane (Op.CraftSync) carries no starting baseline, so it keeps the live bound.
        public const int MaxLivePayloadBytes = HeaderBytes + CraftSnapshotCodec.MaxLivePayloadBytes;

        internal static bool EnsureWireFieldCoverage() => CraftMessageWireProtocolVocabulary.EnsureMessageCoverage();

        internal static bool EnsureWireFieldCoverage(byte subtype) => EnsureWireFieldCoverage() &&
            (subtype == 0
                ? CraftSnapshot.EnsureRecordTypeCoverage()
                : CraftSettlementCodec.IsSettlementSubtype(subtype)
                    ? CraftSettlementCodec.EnsureWireFieldCoverage()
                    : CraftContainerDeltaCodec.IsContainerDeltaSubtype(subtype)
                        ? CraftContainerDeltaCodec.EnsureWireFieldCoverage()
                    : subtype >= 1 && subtype <= 5 && CraftEventCodec.EnsureWireFieldCoverage() &&
                      (subtype != 1 || CraftSnapshot.EnsureRecordTypeCoverage()));

        public static bool TryEncode(ulong lobbyId, ulong hostId, ulong epoch, ulong actorId,
            byte[] payload, out byte[] encoded)
        {
            encoded = null;
            if (!EnsureWireFieldCoverage() || lobbyId == 0 || hostId == 0 || epoch == 0 || actorId == 0 || payload == null ||
                payload.Length < CraftSnapshotCodec.MinimumPayloadBytes || payload.Length > CraftSnapshotCodec.MaxPayloadBytes) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                if (!TryReadBody(frozen, out _, out byte subtype) || !ValidDirection(subtype, hostId, actorId)) return false;
                using (var stream = new MemoryStream(HeaderBytes + frozen.Length))
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write((byte)0x47); writer.Write((byte)0x43); writer.Write((byte)0x52); writer.Write((byte)0x46);
                    writer.Write(Version); writer.Write(lobbyId); writer.Write(hostId); writer.Write(epoch); writer.Write(actorId);
                    writer.Write(frozen.Length); writer.Write(frozen); writer.Flush();
                    encoded = stream.ToArray(); return true;
                }
            }
            catch (Exception) { encoded = null; return false; }
        }

        public static bool TryDecode(byte[] payload, out CraftMessage result)
        {
            result = null;
            if (!EnsureWireFieldCoverage() || payload == null || payload.Length < MinimumPayloadBytes || payload.Length > MaxPayloadBytes) return false;
            try
            {
                byte[] frozen = (byte[])payload.Clone();
                using (var stream = new MemoryStream(frozen, false))
                using (var reader = new BinaryReader(stream))
                {
                    if (reader.ReadByte() != 0x47 || reader.ReadByte() != 0x43 || reader.ReadByte() != 0x52 ||
                        reader.ReadByte() != 0x46 || reader.ReadByte() != Version) return false;
                    ulong lobbyId = reader.ReadUInt64(), hostId = reader.ReadUInt64();
                    ulong epoch = reader.ReadUInt64(), actorId = reader.ReadUInt64();
                    if (lobbyId == 0 || hostId == 0 || epoch == 0 || actorId == 0) return false;
                    int length = reader.ReadInt32();
                    if (length < CraftSnapshotCodec.MinimumPayloadBytes || length > CraftSnapshotCodec.MaxPayloadBytes ||
                        length != stream.Length - stream.Position) return false;
                    byte[] body = reader.ReadBytes(length);
                    if (!TryReadBody(body, out uint sequence, out byte subtype) || !ValidDirection(subtype, hostId, actorId)) return false;
                    result = new CraftMessage(lobbyId, hostId, epoch, actorId, sequence, subtype, body);
                    return true;
                }
            }
            catch (Exception) { result = null; return false; }
        }

        private static bool ValidDirection(byte subtype, ulong hostId, ulong actorId) =>
            subtype == 0 || (CraftContainerDeltaCodec.IsContainerDeltaSubtype(subtype)
                ? (subtype == CraftContainerDeltaCodec.SubAnswer ? actorId == hostId : actorId != hostId)
                : CraftSettlementLanePolicy.IsSettlementSubtype(subtype)
                ? CraftSettlementLanePolicy.IsSentBy(subtype, actorId == hostId)
                : subtype == 5 ? actorId == hostId : actorId != hostId);

        private static bool TryReadBody(byte[] body, out uint sequence, out byte subtype)
        {
            sequence = 0; subtype = 0;
            if (!EnsureWireFieldCoverage() || body == null || body.Length < 2) return false;
            if (body[1] == 0)
            {
                if (!CraftSnapshotCodec.TryDecode(body, out var snapshot)) return false;
                sequence = snapshot.Sequence; return true;
            }
            if (CraftSettlementCodec.IsSettlementSubtype(body[1]))
            {
                if (!CraftSettlementCodec.TryDecode(body, out var settlement)) return false;
                sequence = settlement.Sequence; subtype = settlement.Subtype; return true;
            }
            if (CraftContainerDeltaCodec.IsContainerDeltaSubtype(body[1]))
            {
                if (!CraftContainerDeltaCodec.TryDecode(body, out var delta)) return false;
                sequence = delta.Sequence; subtype = delta.Subtype; return true;
            }
            if (!CraftEventCodec.EnsureWireFieldCoverage()) return false;
            if (!CraftEventCodec.TryDecode(body, out var incoming)) return false;
            sequence = incoming.Sequence; subtype = incoming.Subtype; return true;
        }
    }
}
