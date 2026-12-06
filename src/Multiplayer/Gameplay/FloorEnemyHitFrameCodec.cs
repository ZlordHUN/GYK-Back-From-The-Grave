using System;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// An enemy's hit on a remote occupant's avatar, on a floor its holder runs (decision 101, slice d-floor2b6).
    /// The holder sends it as the claim (combat sub-type 25, holder to host), and the host carries it to the victim
    /// as the relay (sub-type 26) with <see cref="Holder"/> set to the authenticated sender. The claim carries no
    /// holder. <see cref="Damage"/> is the native damage the holder computed for the hit, and <see cref="Direction"/>
    /// is the native hit direction in degrees.
    /// </summary>
    internal struct FloorEnemyHitFrame
    {
        public ulong Incarnation;
        public ulong Holder;
        public ulong Victim;
        public int Level;
        public int SpawnerX;
        public int SpawnerY;
        public int Slot;
        public string ObjId;
        public float Damage;
        public float Direction;
    }

    /// <summary>
    /// Pure encode and decode for the enemy hit frames. A frame is read whole or refused: a wrong version, a bad
    /// length, an object ID over its bound, a zero identity, a level below one, a negative slot, a non-finite value,
    /// a direction outside a half turn, a zero holder on a relay, or trailing bytes refuse the frame before any
    /// field is used. Each sub-type has its own version step.
    /// </summary>
    internal static class FloorEnemyHitFrameCodec
    {
        /// <summary>Payload version of the claim body (sub-type 25). Its first step in revision 66.</summary>
        internal const byte ClaimVersion = 1;

        /// <summary>Payload version of the relay body (sub-type 26). Its first step in revision 66.</summary>
        internal const byte RelayVersion = 1;

        /// <summary>Largest object ID the frames carry, in UTF-8 bytes.</summary>
        internal const int MaximumObjIdBytes = 64;

        /// <summary>Largest claim body the codec accepts or writes.</summary>
        internal const int MaximumClaimBytes = 160;

        /// <summary>Largest relay body the codec accepts or writes.</summary>
        internal const int MaximumRelayBytes = 168;

        internal static bool TryEncodeClaim(FloorEnemyHitFrame frame, out byte[] bytes)
        {
            bytes = null;
            return TryEncode(ClaimVersion, frame, false, MaximumClaimBytes, out bytes);
        }

        internal static bool TryEncodeRelay(FloorEnemyHitFrame frame, out byte[] bytes)
        {
            bytes = null;
            return TryEncode(RelayVersion, frame, true, MaximumRelayBytes, out bytes);
        }

        internal static bool TryDecodeClaim(byte[] bytes, out FloorEnemyHitFrame frame)
        {
            return TryDecode(bytes, ClaimVersion, false, MaximumClaimBytes, out frame);
        }

        internal static bool TryDecodeRelay(byte[] bytes, out FloorEnemyHitFrame frame)
        {
            return TryDecode(bytes, RelayVersion, true, MaximumRelayBytes, out frame);
        }

        private static bool TryEncode(byte version, FloorEnemyHitFrame frame, bool relay, int maximum, out byte[] bytes)
        {
            bytes = null;
            if (!IsValid(frame, relay) || !TryObjIdBytes(frame.ObjId, out byte[] objId))
                return false;

            using (var stream = new MemoryStream(maximum))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(version);
                writer.Write(frame.Incarnation);
                if (relay) writer.Write(frame.Holder);
                writer.Write(frame.Victim);
                writer.Write(frame.Level);
                writer.Write(frame.SpawnerX);
                writer.Write(frame.SpawnerY);
                writer.Write(frame.Slot);
                writer.Write((byte)objId.Length);
                writer.Write(objId);
                writer.Write(frame.Damage);
                writer.Write(frame.Direction);
                writer.Flush();
                bytes = stream.ToArray();
            }

            return bytes.Length <= maximum;
        }

        private static bool TryDecode(byte[] bytes, byte version, bool relay, int maximum, out FloorEnemyHitFrame frame)
        {
            frame = default(FloorEnemyHitFrame);
            if (bytes == null || bytes.Length > maximum)
                return false;

            try
            {
                using (var stream = new MemoryStream(bytes, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8))
                {
                    if (reader.ReadByte() != version)
                        return false;

                    var decoded = new FloorEnemyHitFrame { Incarnation = reader.ReadUInt64() };
                    if (relay) decoded.Holder = reader.ReadUInt64();
                    decoded.Victim = reader.ReadUInt64();
                    decoded.Level = reader.ReadInt32();
                    decoded.SpawnerX = reader.ReadInt32();
                    decoded.SpawnerY = reader.ReadInt32();
                    decoded.Slot = reader.ReadInt32();
                    int objIdLength = reader.ReadByte();
                    if (objIdLength > MaximumObjIdBytes)
                        return false;
                    decoded.ObjId = ReadObjId(reader, objIdLength);
                    decoded.Damage = reader.ReadSingle();
                    decoded.Direction = reader.ReadSingle();
                    if (stream.Position != stream.Length || decoded.ObjId == null || !IsValid(decoded, relay))
                        return false;

                    frame = decoded;
                    return true;
                }
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }

        private static bool IsValid(FloorEnemyHitFrame frame, bool relay)
        {
            return frame.Incarnation != 0UL && frame.Victim != 0UL && (!relay || frame.Holder != 0UL) &&
                frame.Level >= 1 && frame.Slot >= 0 && IsFinite(frame.Damage) && frame.Damage > 0f &&
                IsFinite(frame.Direction) && frame.Direction >= -180f && frame.Direction <= 180f;
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool TryObjIdBytes(string objId, out byte[] bytes)
        {
            bytes = null;
            if (string.IsNullOrEmpty(objId))
                return false;
            byte[] encoded = Encoding.UTF8.GetBytes(objId);
            if (encoded.Length == 0 || encoded.Length > MaximumObjIdBytes)
                return false;
            bytes = encoded;
            return true;
        }

        private static string ReadObjId(BinaryReader reader, int length)
        {
            if (length <= 0)
                return null;
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length)
                return null;
            return Encoding.UTF8.GetString(bytes);
        }
    }
}
