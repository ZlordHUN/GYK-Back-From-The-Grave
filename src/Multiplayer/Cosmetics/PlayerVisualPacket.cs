using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>Visual-only carry identity travels alongside the fast sprite deltas.</summary>
    internal sealed class PlayerVisualPacket
    {
        internal ulong Epoch;
        internal uint Sequence;
        internal float ScaleX;
        // Pose stamp (payload version 4). The same fields as the animator-global
        // parity payload: see PlayerParityPoseStampCodec. Zero action sequence
        // means no movement action yet (decision AA).
        internal uint PoseSequence;
        internal byte OwnerKind;
        internal uint ActionSequence;
        internal string CarryItemId = string.Empty;
        internal string CarryDropNetId = string.Empty;
        internal List<string> Entries = new List<string>();
    }

    internal static class PlayerVisualPacketCodec
    {
        // Version 4 adds the pose stamp after ScaleX (protocol revision 66). Version 3 is refused.
        internal const byte Version = 4;
        internal const int MaxPayloadBytes = 128 * 1024;
        internal const int MaxEntries = 1024;
        internal const int MaxItemIdBytes = 256;
        internal const int MaxDropIdBytes = 32;
        internal const int MaxEntryBytes = 4096;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        internal static bool IsValidCarryId(string id)
        {
            if (id == null || id.Length > MaxItemIdBytes ||
                !string.Equals(id, id.Trim(), StringComparison.Ordinal)) return false;
            for (int i = 0; i < id.Length; i++)
                if (char.IsControl(id[i])) return false;
            try { return Utf8.GetByteCount(id) <= MaxItemIdBytes; }
            catch (ArgumentException) { return false; }
        }

        internal static byte[] Encode(PlayerVisualPacket packet)
        {
            if (packet == null || packet.Epoch == 0 || packet.Sequence == 0 ||
                float.IsNaN(packet.ScaleX) || float.IsInfinity(packet.ScaleX) ||
                !IsValidCarryId(packet.CarryItemId) || packet.Entries == null ||
                !IsValidDropId(packet.CarryDropNetId, packet.CarryItemId) ||
                !PlayerParityPoseStampCodec.IsValid(packet.PoseSequence, packet.OwnerKind) ||
                packet.Entries.Count > MaxEntries) return null;
            try
            {
                using (var stream = new MemoryStream(4096))
                using (var writer = new BinaryWriter(stream, Utf8))
                {
                    writer.Write(Version);
                    writer.Write(packet.Epoch);
                    writer.Write(packet.Sequence);
                    writer.Write(packet.ScaleX);
                    PlayerParityPoseStampCodec.Write(writer, packet.PoseSequence, packet.OwnerKind, packet.ActionSequence);
                    if (!WriteText(writer, packet.CarryItemId, MaxItemIdBytes)) return null;
                    if (!WriteText(writer, packet.CarryDropNetId, MaxDropIdBytes)) return null;
                    writer.Write((ushort)packet.Entries.Count);
                    foreach (string entry in packet.Entries)
                    {
                        if (string.IsNullOrEmpty(entry) || !WriteText(writer, entry, MaxEntryBytes) ||
                            stream.Length > MaxPayloadBytes) return null;
                    }
                    writer.Flush();
                    return stream.ToArray();
                }
            }
            catch (ArgumentException) { return null; }
        }

        internal static bool TryDecode(byte[] payload, out PlayerVisualPacket packet)
        {
            packet = null;
            if (payload == null || payload.Length > MaxPayloadBytes) return false;
            try
            {
                using (var stream = new MemoryStream(payload, false))
                using (var reader = new BinaryReader(stream, Utf8))
                {
                    if (reader.ReadByte() != Version) return false;
                    var candidate = new PlayerVisualPacket
                    {
                        Epoch = reader.ReadUInt64(), Sequence = reader.ReadUInt32(),
                        ScaleX = reader.ReadSingle()
                    };
                    if (!PlayerParityPoseStampCodec.TryRead(reader, out candidate.PoseSequence,
                            out candidate.OwnerKind, out candidate.ActionSequence)) return false;
                    if (candidate.Epoch == 0 || candidate.Sequence == 0 ||
                        float.IsNaN(candidate.ScaleX) || float.IsInfinity(candidate.ScaleX) ||
                        !ReadText(reader, MaxItemIdBytes, out candidate.CarryItemId) ||
                        !IsValidCarryId(candidate.CarryItemId) ||
                        !ReadText(reader, MaxDropIdBytes, out candidate.CarryDropNetId) ||
                        !IsValidDropId(candidate.CarryDropNetId, candidate.CarryItemId)) return false;
                    int count = reader.ReadUInt16();
                    if (count > MaxEntries) return false;
                    for (int i = 0; i < count; i++)
                    {
                        if (!ReadText(reader, MaxEntryBytes, out string entry) || entry.Length == 0)
                            return false;
                        candidate.Entries.Add(entry);
                    }
                    if (stream.Position != stream.Length) return false;
                    packet = candidate;
                    return true;
                }
            }
            catch (IOException) { return false; }
            catch (ArgumentException) { return false; }
        }

        private static bool WriteText(BinaryWriter writer, string value, int maxBytes)
        {
            if (value == null || value.Length > maxBytes) return false;
            byte[] bytes = Utf8.GetBytes(value);
            if (bytes.Length > maxBytes) return false;
            writer.Write((ushort)bytes.Length);
            writer.Write(bytes);
            return true;
        }

        internal static bool IsValidDropId(string id, string itemId) => id != null &&
            (id.Length == 0 || (!string.IsNullOrEmpty(itemId) && CombatSync.IsValidDropNetId(id)));

        private static bool ReadText(BinaryReader reader, int maxBytes, out string value)
        {
            value = null;
            int bytes = reader.ReadUInt16();
            if (bytes > maxBytes || bytes > reader.BaseStream.Length - reader.BaseStream.Position)
                return false;
            value = Utf8.GetString(reader.ReadBytes(bytes));
            return true;
        }
    }

    /// <summary>
    /// Carry is a complete tiny state on every packet, unlike the independent
    /// sprite deltas. A delayed reliable full visual packet must not resurrect
    /// an item after a newer unreliable drop. Lifetime is owned by the avatar map.
    /// </summary>
    internal sealed class PlayerCarryVisualCursor
    {
        internal bool HasValue { get; private set; }
        internal string ItemId { get; private set; } = string.Empty;
        internal uint Sequence { get; private set; }

        internal bool CanAccept(ulong currentEpoch, PlayerVisualPacket packet)
        {
            return packet != null && currentEpoch != 0 && packet.Epoch == currentEpoch &&
                packet.Sequence != 0 && PlayerVisualPacketCodec.IsValidCarryId(packet.CarryItemId) &&
                PlayerVisualPacketCodec.IsValidDropId(packet.CarryDropNetId, packet.CarryItemId) &&
                (!HasValue || unchecked((int)(packet.Sequence - Sequence)) > 0);
        }

        internal bool TryAccept(ulong currentEpoch, PlayerVisualPacket packet)
        {
            if (!CanAccept(currentEpoch, packet)) return false;
            HasValue = true;
            Sequence = packet.Sequence;
            ItemId = packet.CarryItemId;
            return true;
        }
    }
}
