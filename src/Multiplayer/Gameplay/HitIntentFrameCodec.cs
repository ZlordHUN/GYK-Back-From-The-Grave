using System;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// A member's hit intent (combat sub-type 17, member to host). The sub-type,
    /// the combat payload version and the sequence come before this body, as for
    /// every combat frame. The body starts with its own payload version.
    /// </summary>
    internal struct HitIntentFrame
    {
        public ulong Incarnation;
        public ulong OperationId;
        public long TargetUniqueId;
        public string TargetObjId;
        public float DamageClaim;
    }

    /// <summary>
    /// The host's canonical HP and verdict (combat sub-type 18, host to peers).
    /// The body starts with its own payload version.
    /// </summary>
    internal struct CanonicalHpFrame
    {
        public ulong Incarnation;
        public ulong Attacker;
        public ulong OperationId;
        public long TargetUniqueId;
        public string TargetObjId;
        public ulong Revision;
        public float Hp;
        public HitVerdict Verdict;
        public HitRefusal Refusal;
        public bool Died;
        public ulong Killer;
    }

    /// <summary>
    /// Pure encode and decode for the two hit-arbitration frames. A frame is
    /// read whole or refused: a wrong version, a bad length, an object ID over
    /// its bound, a non-finite value, an unknown enum value or trailing bytes
    /// refuse the frame before any field is used.
    /// </summary>
    internal static class HitIntentFrameCodec
    {
        /// <summary>Payload version of the intent body (sub-type 17).</summary>
        internal const byte IntentVersion = 1;

        /// <summary>Payload version of the canonical body (sub-type 18).</summary>
        internal const byte CanonicalVersion = 1;

        /// <summary>Largest object ID the frames carry, in UTF-8 bytes.</summary>
        internal const int MaximumObjIdBytes = 64;

        /// <summary>Largest intent body the codec accepts or writes.</summary>
        internal const int MaximumIntentBytes = 128;

        /// <summary>Largest canonical body the codec accepts or writes.</summary>
        internal const int MaximumCanonicalBytes = 256;

        internal static bool TryEncodeIntent(HitIntentFrame frame, out byte[] bytes)
        {
            bytes = null;
            if (frame.TargetUniqueId <= 0L || frame.OperationId == 0UL || frame.Incarnation == 0UL ||
                !IsFinite(frame.DamageClaim) || !TryObjIdBytes(frame.TargetObjId, out byte[] objId))
            {
                return false;
            }

            using (var stream = new MemoryStream(MaximumIntentBytes))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(IntentVersion);
                writer.Write(frame.Incarnation);
                writer.Write(frame.OperationId);
                writer.Write(frame.TargetUniqueId);
                writer.Write((byte)objId.Length);
                writer.Write(objId);
                writer.Write(frame.DamageClaim);
                writer.Flush();
                bytes = stream.ToArray();
            }

            return bytes.Length <= MaximumIntentBytes;
        }

        internal static bool TryDecodeIntent(byte[] bytes, out HitIntentFrame frame)
        {
            frame = default(HitIntentFrame);
            if (bytes == null || bytes.Length > MaximumIntentBytes)
                return false;

            try
            {
                using (var stream = new MemoryStream(bytes, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8))
                {
                    if (reader.ReadByte() != IntentVersion)
                        return false;

                    var decoded = new HitIntentFrame
                    {
                        Incarnation = reader.ReadUInt64(),
                        OperationId = reader.ReadUInt64(),
                        TargetUniqueId = reader.ReadInt64()
                    };
                    int objIdLength = reader.ReadByte();
                    if (objIdLength > MaximumObjIdBytes)
                        return false;
                    decoded.TargetObjId = ReadObjId(reader, objIdLength);
                    decoded.DamageClaim = reader.ReadSingle();
                    if (stream.Position != stream.Length || decoded.TargetObjId == null)
                        return false;

                    if (decoded.Incarnation == 0UL || decoded.OperationId == 0UL ||
                        decoded.TargetUniqueId <= 0L || !IsFinite(decoded.DamageClaim))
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

        internal static bool TryEncodeCanonical(CanonicalHpFrame frame, out byte[] bytes)
        {
            bytes = null;
            if (frame.TargetUniqueId <= 0L || frame.Incarnation == 0UL || !IsFinite(frame.Hp) ||
                frame.Hp < 0f || !TryObjIdBytes(frame.TargetObjId, out byte[] objId) ||
                !IsKnownVerdict(frame.Verdict) || !IsKnownRefusal(frame.Refusal))
            {
                return false;
            }

            using (var stream = new MemoryStream(MaximumCanonicalBytes))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(CanonicalVersion);
                writer.Write(frame.Incarnation);
                writer.Write(frame.Attacker);
                writer.Write(frame.OperationId);
                writer.Write(frame.TargetUniqueId);
                writer.Write((byte)objId.Length);
                writer.Write(objId);
                writer.Write(frame.Revision);
                writer.Write(frame.Hp);
                writer.Write((byte)frame.Verdict);
                writer.Write((byte)frame.Refusal);
                writer.Write((byte)(frame.Died ? 1 : 0));
                writer.Write(frame.Killer);
                writer.Flush();
                bytes = stream.ToArray();
            }

            return bytes.Length <= MaximumCanonicalBytes;
        }

        internal static bool TryDecodeCanonical(byte[] bytes, out CanonicalHpFrame frame)
        {
            frame = default(CanonicalHpFrame);
            if (bytes == null || bytes.Length > MaximumCanonicalBytes)
                return false;

            try
            {
                using (var stream = new MemoryStream(bytes, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8))
                {
                    if (reader.ReadByte() != CanonicalVersion)
                        return false;

                    var decoded = new CanonicalHpFrame
                    {
                        Incarnation = reader.ReadUInt64(),
                        Attacker = reader.ReadUInt64(),
                        OperationId = reader.ReadUInt64(),
                        TargetUniqueId = reader.ReadInt64()
                    };
                    int objIdLength = reader.ReadByte();
                    if (objIdLength > MaximumObjIdBytes)
                        return false;
                    decoded.TargetObjId = ReadObjId(reader, objIdLength);
                    decoded.Revision = reader.ReadUInt64();
                    decoded.Hp = reader.ReadSingle();
                    byte verdict = reader.ReadByte();
                    byte refusal = reader.ReadByte();
                    byte died = reader.ReadByte();
                    decoded.Killer = reader.ReadUInt64();
                    if (stream.Position != stream.Length || decoded.TargetObjId == null)
                        return false;

                    if (decoded.Incarnation == 0UL || decoded.TargetUniqueId <= 0L ||
                        !IsFinite(decoded.Hp) || decoded.Hp < 0f || died > 1 ||
                        verdict > (byte)HitVerdict.Duplicate || !IsKnownRefusal((HitRefusal)refusal))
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

        private static bool TryObjIdBytes(string objId, out byte[] bytes)
        {
            bytes = null;
            if (string.IsNullOrEmpty(objId))
                return false;

            bytes = Encoding.UTF8.GetBytes(objId);
            return bytes.Length <= MaximumObjIdBytes;
        }

        // Null for an empty ID, which the decoders refuse.
        private static string ReadObjId(BinaryReader reader, int length)
        {
            if (length == 0)
                return null;

            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length)
                throw new EndOfStreamException();
            return Encoding.UTF8.GetString(bytes);
        }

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
    }
}
