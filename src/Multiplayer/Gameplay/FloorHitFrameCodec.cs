using System;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// An occupant's hit on a mirror of a holder's floor mob (combat sub-type 21, occupant to host). The host
    /// relays it to the holder as the same body with <see cref="Attacker"/> set to the authenticated sender
    /// (sub-type 22). The occupant sends zero there. The body starts with its own payload version.
    /// </summary>
    internal struct FloorHitIntentFrame
    {
        public ulong Incarnation;
        public ulong Attacker;
        public ulong OperationId;
        public int Level;
        public int SpawnerX;
        public int SpawnerY;
        public int Slot;
        public string ObjId;
        public float DamageClaim;
    }

    /// <summary>
    /// The holder's verdict on one floor hit (combat sub-type 23, holder to host, then 24, host to the sender).
    /// The body starts with its own payload version.
    /// </summary>
    internal struct FloorHitVerdictFrame
    {
        public ulong Incarnation;
        public ulong Attacker;
        public ulong OperationId;
        public int Level;
        public int SpawnerX;
        public int SpawnerY;
        public int Slot;
        public float Hp;
        public HitVerdict Verdict;
        public HitRefusal Refusal;
        public bool Died;
        public ulong Killer;
    }

    /// <summary>
    /// Pure encode and decode for the floor hit frames. A frame is read whole or refused: a wrong version, a bad
    /// length, an object ID over its bound, a zero identity, a level below one, a negative slot, a non-finite
    /// value, an unknown enum value or trailing bytes refuse the frame before any field is used.
    /// </summary>
    internal static class FloorHitFrameCodec
    {
        /// <summary>Payload version of the intent body (sub-types 21 and 22). Its first step in revision 66.</summary>
        internal const byte IntentVersion = 1;

        /// <summary>Payload version of the verdict body (sub-types 23 and 24). Its first step in revision 66.</summary>
        internal const byte VerdictVersion = 1;

        /// <summary>Largest object ID the frames carry, in UTF-8 bytes.</summary>
        internal const int MaximumObjIdBytes = 64;

        /// <summary>Largest intent body the codec accepts or writes.</summary>
        internal const int MaximumIntentBytes = 160;

        /// <summary>Largest verdict body the codec accepts or writes.</summary>
        internal const int MaximumVerdictBytes = 96;

        internal static bool TryEncodeIntent(FloorHitIntentFrame frame, out byte[] bytes)
        {
            bytes = null;
            if (!IsKnownIdentity(frame.Incarnation, frame.OperationId) || frame.Level < 1 || frame.Slot < 0 ||
                !IsFinite(frame.DamageClaim) || !TryObjIdBytes(frame.ObjId, out byte[] objId))
            {
                return false;
            }

            using (var stream = new MemoryStream(MaximumIntentBytes))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(IntentVersion);
                writer.Write(frame.Incarnation);
                writer.Write(frame.Attacker);
                writer.Write(frame.OperationId);
                writer.Write(frame.Level);
                writer.Write(frame.SpawnerX);
                writer.Write(frame.SpawnerY);
                writer.Write(frame.Slot);
                writer.Write((byte)objId.Length);
                writer.Write(objId);
                writer.Write(frame.DamageClaim);
                writer.Flush();
                bytes = stream.ToArray();
            }

            return bytes.Length <= MaximumIntentBytes;
        }

        internal static bool TryDecodeIntent(byte[] bytes, out FloorHitIntentFrame frame)
        {
            frame = default(FloorHitIntentFrame);
            if (bytes == null || bytes.Length > MaximumIntentBytes)
                return false;

            try
            {
                using (var stream = new MemoryStream(bytes, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8))
                {
                    if (reader.ReadByte() != IntentVersion)
                        return false;

                    var decoded = new FloorHitIntentFrame
                    {
                        Incarnation = reader.ReadUInt64(),
                        Attacker = reader.ReadUInt64(),
                        OperationId = reader.ReadUInt64(),
                        Level = reader.ReadInt32(),
                        SpawnerX = reader.ReadInt32(),
                        SpawnerY = reader.ReadInt32(),
                        Slot = reader.ReadInt32()
                    };
                    int objIdLength = reader.ReadByte();
                    if (objIdLength > MaximumObjIdBytes)
                        return false;
                    decoded.ObjId = ReadObjId(reader, objIdLength);
                    decoded.DamageClaim = reader.ReadSingle();
                    if (stream.Position != stream.Length || decoded.ObjId == null)
                        return false;

                    if (!IsKnownIdentity(decoded.Incarnation, decoded.OperationId) || decoded.Level < 1 ||
                        decoded.Slot < 0 || !IsFinite(decoded.DamageClaim))
                    {
                        return false;
                    }

                    frame = decoded;
                    return true;
                }
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }

        internal static bool TryEncodeVerdict(FloorHitVerdictFrame frame, out byte[] bytes)
        {
            bytes = null;
            if (!IsKnownIdentity(frame.Incarnation, frame.OperationId) || frame.Level < 1 || frame.Slot < 0 ||
                !IsFinite(frame.Hp) || frame.Hp < 0f || !IsKnownVerdict(frame.Verdict) || !IsKnownRefusal(frame.Refusal))
            {
                return false;
            }

            using (var stream = new MemoryStream(MaximumVerdictBytes))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(VerdictVersion);
                writer.Write(frame.Incarnation);
                writer.Write(frame.Attacker);
                writer.Write(frame.OperationId);
                writer.Write(frame.Level);
                writer.Write(frame.SpawnerX);
                writer.Write(frame.SpawnerY);
                writer.Write(frame.Slot);
                writer.Write(frame.Hp);
                writer.Write((byte)frame.Verdict);
                writer.Write((byte)frame.Refusal);
                writer.Write((byte)(frame.Died ? 1 : 0));
                writer.Write(frame.Killer);
                writer.Flush();
                bytes = stream.ToArray();
            }

            return bytes.Length <= MaximumVerdictBytes;
        }

        internal static bool TryDecodeVerdict(byte[] bytes, out FloorHitVerdictFrame frame)
        {
            frame = default(FloorHitVerdictFrame);
            if (bytes == null || bytes.Length > MaximumVerdictBytes)
                return false;

            try
            {
                using (var stream = new MemoryStream(bytes, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8))
                {
                    if (reader.ReadByte() != VerdictVersion)
                        return false;

                    var decoded = new FloorHitVerdictFrame
                    {
                        Incarnation = reader.ReadUInt64(),
                        Attacker = reader.ReadUInt64(),
                        OperationId = reader.ReadUInt64(),
                        Level = reader.ReadInt32(),
                        SpawnerX = reader.ReadInt32(),
                        SpawnerY = reader.ReadInt32(),
                        Slot = reader.ReadInt32(),
                        Hp = reader.ReadSingle()
                    };
                    byte verdict = reader.ReadByte();
                    byte refusal = reader.ReadByte();
                    byte died = reader.ReadByte();
                    decoded.Killer = reader.ReadUInt64();
                    if (stream.Position != stream.Length)
                        return false;

                    if (!IsKnownIdentity(decoded.Incarnation, decoded.OperationId) || decoded.Level < 1 ||
                        decoded.Slot < 0 || !IsFinite(decoded.Hp) || decoded.Hp < 0f ||
                        died > 1 || !IsKnownVerdict((HitVerdict)verdict) || !IsKnownRefusal((HitRefusal)refusal))
                    {
                        return false;
                    }

                    decoded.Verdict = (HitVerdict)verdict;
                    decoded.Refusal = (HitRefusal)refusal;
                    decoded.Died = died == 1;
                    frame = decoded;
                    return true;
                }
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }

        private static bool IsKnownIdentity(ulong incarnation, ulong operation) =>
            incarnation != 0UL && operation != 0UL;

        private static bool IsKnownVerdict(HitVerdict verdict) =>
            verdict == HitVerdict.Refused || verdict == HitVerdict.Applied || verdict == HitVerdict.Duplicate;

        private static bool IsKnownRefusal(HitRefusal refusal)
        {
            switch (refusal)
            {
                case HitRefusal.None:
                case HitRefusal.InvalidAttacker:
                case HitRefusal.UnknownTarget:
                case HitRefusal.InvalidTime:
                case HitRefusal.NonFiniteDamage:
                case HitRefusal.DamageOutOfBound:
                case HitRefusal.CadenceExceeded:
                case HitRefusal.DeadTarget:
                case HitRefusal.InvalidIncarnation:
                case HitRefusal.TargetLimit:
                    return true;
                default:
                    return false;
            }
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
