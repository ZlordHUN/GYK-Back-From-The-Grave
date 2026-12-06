using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One floor drop create (combat sub-type 27, decision DX). It carries the floor it belongs to, the floor's S1
    /// reference, the reserved member (0 for a shared drop) and, for a reserved drop, the floor slot of the mob
    /// that dropped it, so the host can match the holder's verdict.
    /// </summary>
    internal sealed class FloorDropCreateFrame
    {
        internal int Level;
        internal DungeonFloorReference Reference;
        internal ulong ReservedTo;
        internal int KillSpawnerX;
        internal int KillSpawnerY;
        internal int KillSlot;
        internal string ItemId;
        internal int Value;
        internal float X;
        internal float Y;
        internal float Z;
        internal string ZoneId;
        internal string NetId;
        internal string ItemJson;
    }

    /// <summary>
    /// The wire body of sub-type 27, after the sub-type and sequence. Every field is bounded, and a body with bytes
    /// left over, or one that stops early, is refused whole. The reference is four fields and a digest, the same as
    /// the floor reference on the entry frames.
    /// </summary>
    internal static class FloorDropFrameCodec
    {
        // The body's own version step inside protocol revision 66. Any other version byte is refused before a field is read.
        internal const byte DropCreateVersion = 1;
        internal const int MaxNetIdChars = 32;
        internal const int MaxItemJsonChars = 262144;
        internal const int MaxItemIdChars = 128;
        internal const int MaxZoneIdChars = 64;

        internal static bool TryEncode(FloorDropCreateFrame frame, out byte[] body)
        {
            body = null;
            if (frame == null || frame.Reference == null || frame.Reference.Level != frame.Level ||
                !DungeonFloorReference.IsLevelValid(frame.Level) || string.IsNullOrEmpty(frame.ItemId) ||
                frame.Value <= 0 ||
                string.IsNullOrEmpty(frame.ItemJson) || frame.ItemJson.Length > MaxItemJsonChars ||
                frame.ItemId.Length > MaxItemIdChars || (frame.NetId ?? string.Empty).Length > MaxNetIdChars ||
                (frame.ZoneId ?? string.Empty).Length > MaxZoneIdChars ||
                !IsFinite(frame.X) || !IsFinite(frame.Y) || !IsFinite(frame.Z))
                return false;
            using (var stream = new MemoryStream(512 + frame.ItemJson.Length))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(DropCreateVersion);
                bw.Write(frame.Level);
                bw.Write(frame.Reference.Seed);
                bw.Write(frame.Reference.RandomCalls);
                bw.Write(frame.Reference.ObjectCount);
                bw.Write(frame.Reference.Digest);
                bw.Write(frame.ReservedTo);
                bw.Write(frame.KillSpawnerX);
                bw.Write(frame.KillSpawnerY);
                bw.Write(frame.KillSlot);
                bw.Write(frame.ItemId);
                bw.Write(frame.Value);
                bw.Write(frame.X);
                bw.Write(frame.Y);
                bw.Write(frame.Z);
                bw.Write(frame.ZoneId ?? string.Empty);
                bw.Write(frame.NetId ?? string.Empty);
                bw.Write(frame.ItemJson);
                bw.Flush();
                body = stream.ToArray();
            }
            return true;
        }

        internal static bool TryDecode(byte[] body, out FloorDropCreateFrame frame)
        {
            frame = null;
            if (body == null) return false;
            try
            {
                using (var stream = new MemoryStream(body, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8))
                {
                    if (reader.ReadByte() != DropCreateVersion) return false;
                    int level = reader.ReadInt32();
                    int seed = reader.ReadInt32(), calls = reader.ReadInt32(), objects = reader.ReadInt32();
                    byte[] digest = reader.ReadBytes(DungeonFloorReference.DigestBytes);
                    if (digest.Length != DungeonFloorReference.DigestBytes) return false;
                    if (!DungeonFloorReference.TryFromWire(level, seed, calls, objects, digest, out DungeonFloorReference reference))
                        return false;
                    var built = new FloorDropCreateFrame { Level = level, Reference = reference };
                    built.ReservedTo = reader.ReadUInt64();
                    built.KillSpawnerX = reader.ReadInt32();
                    built.KillSpawnerY = reader.ReadInt32();
                    built.KillSlot = reader.ReadInt32();
                    if (!BoundedBinaryReads.TryReadString(reader, MaxItemIdChars, out built.ItemId) || string.IsNullOrEmpty(built.ItemId))
                        return false;
                    built.Value = reader.ReadInt32();
                    if (built.Value <= 0) return false;
                    built.X = reader.ReadSingle();
                    built.Y = reader.ReadSingle();
                    built.Z = reader.ReadSingle();
                    if (!BoundedBinaryReads.TryReadString(reader, MaxZoneIdChars, out built.ZoneId)) return false;
                    if (!BoundedBinaryReads.TryReadString(reader, MaxNetIdChars, out built.NetId)) return false;
                    if (!BoundedBinaryReads.TryReadString(reader, MaxItemJsonChars, out built.ItemJson) ||
                        string.IsNullOrEmpty(built.ItemJson)) return false;
                    if (stream.Position != stream.Length) return false;
                    if (!IsFinite(built.X) || !IsFinite(built.Y) || !IsFinite(built.Z)) return false;
                    frame = built;
                    return true;
                }
            }
            catch (IOException) { return false; }
            catch (FormatException) { return false; }
            catch (ArgumentException) { return false; }
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }

    /// <summary>
    /// d-floor3. An occupant's request for the floor drops it lacks (combat sub-type 29, revision 66). The host replays
    /// each named key it still holds, as sub-type 27 creates, to the requester only. The body is the version, the floor
    /// level, and at most <see cref="MaxKeys"/> drop keys.
    /// </summary>
    internal static class FloorDropReplayRequestCodec
    {
        internal const byte RequestVersion = 1;
        internal const int MaxKeys = DungeonFloorLiveSnapshot.MaxDropsPerFloor;

        internal static bool TryEncode(int level, IList<string> keys, out byte[] body)
        {
            body = null;
            if (!DungeonFloorReference.IsLevelValid(level) || keys == null || keys.Count == 0 || keys.Count > MaxKeys)
                return false;
            foreach (string key in keys)
                if (string.IsNullOrEmpty(key) || key.Length > FloorDropFrameCodec.MaxNetIdChars) return false;
            using (var stream = new MemoryStream(64 + keys.Count * 40))
            using (var bw = new BinaryWriter(stream, Encoding.UTF8))
            {
                bw.Write(RequestVersion);
                bw.Write(level);
                bw.Write(keys.Count);
                foreach (string key in keys) bw.Write(key);
                bw.Flush();
                body = stream.ToArray();
            }
            return true;
        }

        internal static bool TryDecode(byte[] body, out int level, out List<string> keys)
        {
            level = 0;
            keys = null;
            if (body == null) return false;
            try
            {
                using (var stream = new MemoryStream(body, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8))
                {
                    if (reader.ReadByte() != RequestVersion) return false;
                    level = reader.ReadInt32();
                    if (!DungeonFloorReference.IsLevelValid(level)) return false;
                    int count = reader.ReadInt32();
                    if (count <= 0 || count > MaxKeys) return false;
                    var list = new List<string>(count);
                    for (int i = 0; i < count; i++)
                    {
                        if (!BoundedBinaryReads.TryReadString(reader, FloorDropFrameCodec.MaxNetIdChars, out string key) ||
                            string.IsNullOrEmpty(key)) return false;
                        list.Add(key);
                    }
                    if (stream.Position != stream.Length) return false;
                    keys = list;
                    return true;
                }
            }
            catch (IOException) { return false; }
            catch (FormatException) { return false; }
            catch (ArgumentException) { return false; }
        }
    }
}
