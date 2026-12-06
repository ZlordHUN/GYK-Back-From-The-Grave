using System;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// A complete bounded v2/v3 work-indicator frame. This value is only a
    /// decoded candidate; the receiver authenticates its actor and target, then
    /// commits sequence acceptance after those checks succeed.
    /// </summary>
    internal struct RemoteWorkIndicatorFrame
    {
        internal byte Version;
        internal uint Sequence;
        internal ulong ActorSteamId;
        internal bool Active;
        internal byte Kind;
        internal long TargetUniqueId;
        internal string TargetObjId;
        internal string TargetCustomTag;
        internal float TargetX;
        internal float TargetY;
        internal float TargetZ;
        internal float Progress;
        internal string WorkId;
        internal bool Resumable;
    }

    /// <summary>
    /// Pure strict parser for the existing work-indicator wire vocabulary. It
    /// adds no fields or version and never accepts a partial frame.
    /// </summary>
    internal static class RemoteWorkIndicatorFrameCodec
    {
        internal const byte LegacyVersion = 2;
        internal const byte CurrentVersion = 3;
        internal const int MaxPayloadBytes = 4096;
        internal const int MaxStringChars = 512;
        private static readonly UTF8Encoding StrictUtf8 =
            new UTF8Encoding(false, true);

        internal static bool TryDecode(
            byte[] payload,
            out RemoteWorkIndicatorFrame frame)
        {
            frame = default(RemoteWorkIndicatorFrame);
            if (payload == null || payload.Length == 0 ||
                payload.Length > MaxPayloadBytes)
            {
                return false;
            }

            try
            {
                using (var stream = new MemoryStream(payload, false))
                using (var reader = new BinaryReader(stream, StrictUtf8))
                {
                    byte version = reader.ReadByte();
                    if (version != CurrentVersion && version != LegacyVersion)
                        return false;

                    uint sequence = reader.ReadUInt32();
                    ulong actor = reader.ReadUInt64();
                    byte activeByte = reader.ReadByte();
                    byte kind = reader.ReadByte();
                    long targetUniqueId = reader.ReadInt64();
                    if (activeByte > 1 || actor == 0UL ||
                        (kind != 1 && kind != 2) || targetUniqueId <= 0)
                        return false;

                    if (!TryReadBoundedString(reader, out string targetObjId) ||
                        !TryReadBoundedString(reader, out string targetCustomTag))
                    {
                        return false;
                    }

                    float x = reader.ReadSingle();
                    float y = reader.ReadSingle();
                    float z = reader.ReadSingle();
                    float progress = reader.ReadSingle();
                    if (!IsBoundedCoordinate(x) || !IsBoundedCoordinate(y) ||
                        !IsBoundedCoordinate(z) || string.IsNullOrEmpty(targetObjId) ||
                        !IsUnitFloat(progress))
                    {
                        return false;
                    }

                    string workId = string.Empty;
                    bool resumable = activeByte != 0 || progress < 0.999f;
                    if (version == CurrentVersion)
                    {
                        if (!TryReadBoundedString(reader, out workId))
                            return false;
                        byte resumableByte = reader.ReadByte();
                        if (resumableByte > 1)
                            return false;
                        resumable = resumableByte != 0;
                    }

                    if (stream.Position != stream.Length)
                        return false;

                    frame = new RemoteWorkIndicatorFrame
                    {
                        Version = version,
                        Sequence = sequence,
                        ActorSteamId = actor,
                        Active = activeByte != 0,
                        Kind = kind,
                        TargetUniqueId = targetUniqueId,
                        TargetObjId = targetObjId,
                        TargetCustomTag = targetCustomTag,
                        TargetX = x,
                        TargetY = y,
                        TargetZ = z,
                        Progress = progress,
                        WorkId = workId,
                        Resumable = resumable
                    };
                    return true;
                }
            }
            catch
            {
                frame = default(RemoteWorkIndicatorFrame);
                return false;
            }
        }

        private static bool TryReadBoundedString(
            BinaryReader reader,
            out string value)
        {
            value = null;
            int byteLength = 0;
            int shift = 0;
            bool complete = false;
            for (int index = 0; index < 5; index++)
            {
                byte current = reader.ReadByte();
                if (index == 4 && (current & 0xF0) != 0)
                    return false;
                if (index > 0 && (current & 0x80) == 0 && current == 0)
                    return false;

                byteLength |= (current & 0x7F) << shift;
                if ((current & 0x80) == 0)
                {
                    complete = true;
                    break;
                }
                shift += 7;
            }

            if (!complete || byteLength < 0 || byteLength > MaxStringChars * 4 ||
                byteLength > reader.BaseStream.Length - reader.BaseStream.Position)
            {
                return false;
            }

            byte[] bytes = reader.ReadBytes(byteLength);
            if (bytes.Length != byteLength)
                return false;

            value = StrictUtf8.GetString(bytes);
            return value.Length <= MaxStringChars;
        }

        private static bool IsUnitFloat(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) &&
                value >= 0f && value <= 1f;
        }

        private static bool IsBoundedCoordinate(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) &&
                value >= -1000000f && value <= 1000000f;
        }
    }
}
