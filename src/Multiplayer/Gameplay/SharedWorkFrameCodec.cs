using System;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// A member's work on a shared ordinary object (combat sub-type 30, member to
    /// host): the object, the session incarnation, the member's own work sequence
    /// and the work amount. The sub-type, the combat payload version and the
    /// transport sender come before this body. The body starts with its own
    /// payload version.
    /// </summary>
    internal struct SharedWorkDeltaFrame
    {
        public ulong Incarnation;
        public uint Sequence;
        public long TargetUniqueId;
        public string TargetObjId;
        public float Amount;
    }

    /// <summary>One contributor in the host's HP frame: the last work sequence the host summed for it.</summary>
    internal struct SharedWorkContributor
    {
        public ulong SteamId;
        public uint LastSequence;
    }

    /// <summary>
    /// The host's HP for a shared ordinary object (combat sub-type 31, host to
    /// peers). It carries the object, the incarnation, the HP and up to four
    /// contributors, each with the last sequence the host summed. The body starts
    /// with its own payload version.
    /// </summary>
    internal struct SharedWorkHpFrame
    {
        public ulong Incarnation;
        public long TargetUniqueId;
        public string TargetObjId;
        public float Hp;
        public SharedWorkContributor[] Contributors;
    }

    /// <summary>
    /// Pure encode and decode for the two shared-work frames. A frame is read
    /// whole or refused: a short body, a wrong version, an object ID over its
    /// bound, a zero incarnation, sequence or Steam ID, a non-finite or
    /// out-of-bound value, more than four contributors, contributors out of
    /// order, or trailing bytes refuse the frame before any field is used.
    /// </summary>
    internal static class SharedWorkFrameCodec
    {
        /// <summary>Payload version of the member's delta body (sub-type 30).</summary>
        internal const byte DeltaVersion = 1;

        /// <summary>Payload version of the host's HP body (sub-type 31).</summary>
        internal const byte HpVersion = 1;

        /// <summary>Largest object ID the frames carry, in UTF-8 bytes.</summary>
        internal const int MaximumObjIdBytes = 64;

        /// <summary>Largest delta body the codec accepts or writes.</summary>
        internal const int MaximumDeltaBytes = 128;

        /// <summary>Largest HP body the codec accepts or writes.</summary>
        internal const int MaximumHpBytes = 192;

        /// <summary>Most contributors one HP frame names: four players at most.</summary>
        internal const int MaximumContributors = 4;

        /// <summary>Largest work amount one delta carries, in HP.</summary>
        internal const float MaximumAmount = 1000f;

        internal static bool TryEncodeDelta(SharedWorkDeltaFrame frame, out byte[] bytes)
        {
            bytes = null;
            if (frame.Incarnation == 0UL || frame.Sequence == 0U || frame.TargetUniqueId <= 0L ||
                !IsPositiveAmount(frame.Amount) || !TryObjIdBytes(frame.TargetObjId, out byte[] objId))
            {
                return false;
            }

            using (var stream = new MemoryStream(MaximumDeltaBytes))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(DeltaVersion);
                writer.Write(frame.Incarnation);
                writer.Write(frame.Sequence);
                writer.Write(frame.TargetUniqueId);
                writer.Write((byte)objId.Length);
                writer.Write(objId);
                writer.Write(frame.Amount);
                writer.Flush();
                bytes = stream.ToArray();
            }

            return bytes.Length <= MaximumDeltaBytes;
        }

        internal static bool TryDecodeDelta(byte[] bytes, out SharedWorkDeltaFrame frame)
        {
            frame = default(SharedWorkDeltaFrame);
            if (bytes == null || bytes.Length > MaximumDeltaBytes)
                return false;

            try
            {
                using (var stream = new MemoryStream(bytes, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8))
                {
                    if (reader.ReadByte() != DeltaVersion)
                        return false;

                    var decoded = new SharedWorkDeltaFrame
                    {
                        Incarnation = reader.ReadUInt64(),
                        Sequence = reader.ReadUInt32(),
                        TargetUniqueId = reader.ReadInt64()
                    };
                    int objIdLength = reader.ReadByte();
                    if (objIdLength == 0 || objIdLength > MaximumObjIdBytes)
                        return false;
                    decoded.TargetObjId = ReadObjId(reader, objIdLength);
                    decoded.Amount = reader.ReadSingle();
                    if (stream.Position != stream.Length || decoded.TargetObjId == null)
                        return false;

                    if (decoded.Incarnation == 0UL || decoded.Sequence == 0U ||
                        decoded.TargetUniqueId <= 0L || !IsPositiveAmount(decoded.Amount))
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

        internal static bool TryEncodeHp(SharedWorkHpFrame frame, out byte[] bytes)
        {
            bytes = null;
            if (frame.Incarnation == 0UL || frame.TargetUniqueId <= 0L || !IsNonNegativeFinite(frame.Hp) ||
                !TryObjIdBytes(frame.TargetObjId, out byte[] objId) || !AreContributorsValid(frame.Contributors))
            {
                return false;
            }

            int count = frame.Contributors.Length;
            using (var stream = new MemoryStream(MaximumHpBytes))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(HpVersion);
                writer.Write(frame.Incarnation);
                writer.Write(frame.TargetUniqueId);
                writer.Write((byte)objId.Length);
                writer.Write(objId);
                writer.Write(frame.Hp);
                writer.Write((byte)count);
                for (int i = 0; i < count; i++)
                {
                    writer.Write(frame.Contributors[i].SteamId);
                    writer.Write(frame.Contributors[i].LastSequence);
                }
                writer.Flush();
                bytes = stream.ToArray();
            }

            return bytes.Length <= MaximumHpBytes;
        }

        internal static bool TryDecodeHp(byte[] bytes, out SharedWorkHpFrame frame)
        {
            frame = default(SharedWorkHpFrame);
            if (bytes == null || bytes.Length > MaximumHpBytes)
                return false;

            try
            {
                using (var stream = new MemoryStream(bytes, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8))
                {
                    if (reader.ReadByte() != HpVersion)
                        return false;

                    var decoded = new SharedWorkHpFrame
                    {
                        Incarnation = reader.ReadUInt64(),
                        TargetUniqueId = reader.ReadInt64()
                    };
                    int objIdLength = reader.ReadByte();
                    if (objIdLength == 0 || objIdLength > MaximumObjIdBytes)
                        return false;
                    decoded.TargetObjId = ReadObjId(reader, objIdLength);
                    decoded.Hp = reader.ReadSingle();
                    int count = reader.ReadByte();
                    if (count > MaximumContributors)
                        return false;
                    decoded.Contributors = new SharedWorkContributor[count];
                    for (int i = 0; i < count; i++)
                    {
                        decoded.Contributors[i] = new SharedWorkContributor
                        {
                            SteamId = reader.ReadUInt64(),
                            LastSequence = reader.ReadUInt32()
                        };
                    }
                    if (stream.Position != stream.Length || decoded.TargetObjId == null)
                        return false;

                    if (decoded.Incarnation == 0UL || decoded.TargetUniqueId <= 0L ||
                        !IsNonNegativeFinite(decoded.Hp) || !AreContributorsValid(decoded.Contributors))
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

        // Contributors are named once each, in ascending Steam ID order, with a
        // nonzero ID and a nonzero sequence, and there are at most four.
        private static bool AreContributorsValid(SharedWorkContributor[] contributors)
        {
            if (contributors == null || contributors.Length > MaximumContributors)
                return false;
            ulong previous = 0UL;
            for (int i = 0; i < contributors.Length; i++)
            {
                SharedWorkContributor c = contributors[i];
                if (c.SteamId == 0UL || c.LastSequence == 0U || c.SteamId <= previous)
                    return false;
                previous = c.SteamId;
            }
            return true;
        }

        private static bool TryObjIdBytes(string objId, out byte[] bytes)
        {
            bytes = null;
            if (string.IsNullOrEmpty(objId))
                return false;

            bytes = Encoding.UTF8.GetBytes(objId);
            return bytes.Length > 0 && bytes.Length <= MaximumObjIdBytes;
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

        private static bool IsPositiveAmount(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value) && value > 0f && value <= MaximumAmount;

        private static bool IsNonNegativeFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value) && value >= 0f;
    }
}
