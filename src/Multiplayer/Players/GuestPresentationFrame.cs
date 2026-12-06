using System;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Decision B3 and D2 wire frame, opcode 138 (protocol 66, unreleased). A client sends one when it wants the
    // other non-host members to see what its own character does: the action tuple and pose stamp that the parity
    // snapshot carries for animation, the item carried overhead, and the area facts. It is presentation only. No
    // campaign JSON, buff, acknowledgement or personal statistic is in it, and nothing in it is an instruction to run
    // a tool, an attack or a control state on the receiver.
    //
    // The frame is born enveloped: it names its author (origin), the session epoch it was made in, the sender's
    // transport nonce and its own sequence. The receiver still takes the sender from the authenticated transport and
    // refuses a body whose origin is someone else. Frames are built only by Encode and read only by TryDecode, which
    // apply the same rules (Validate), so no caller holds a half-checked frame.
    //
    // Layout, little endian: version u8 (1), origin u64 (never zero), session epoch u64 (never zero), sender transport
    // nonce u64 (never zero), sequence u64 (never zero), the pose stamp (PlayerParityPoseStampCodec: pose sequence u32
    // never zero, owner kind u8 generic only, action sequence u32), animation state i32, item type i32, global state
    // i32, direction x f32, direction y f32, flags u8 (1 has overhead, 2 in dungeon, 4 control enabled, no other bit),
    // dungeon level i32 (-1 up to 1,000,000), then four strings, each a byte length and strict UTF-8 text: zone
    // (u16, up to 256 characters), sub-zone (u16, up to 256), dungeon preset name (u16, up to 256) and the overhead
    // item JSON (u32, up to 65,536 characters; empty exactly when the has-overhead flag is clear). Nothing follows the
    // overhead item, and the whole body is at most MaxBodyBytes.
    internal static class GuestPresentationFrame
    {
        internal const byte Version = 1;
        internal const int MaxBodyBytes = 128 * 1024;
        internal const int MaxZoneChars = 256;
        internal const int MaxSubZoneChars = 256;
        internal const int MaxDungeonPresetChars = 256;
        internal const int MaxOverheadChars = 65536;
        internal const int MaxRuntimeInteger = 1000000;
        internal const float MaxCoordinate = 1000000f;

        internal const byte FlagHasOverhead = 1;
        internal const byte FlagInDungeon = 2;
        internal const byte FlagControlEnabled = 4;
        private const byte KnownFlags = FlagHasOverhead | FlagInDungeon | FlagControlEnabled;

        // version, origin, epoch, nonce, sequence, pose stamp, three ints, two floats, flags, level, four lengths.
        internal const int FixedPrefixBytes =
            1 + 8 + 8 + 8 + 8 + PlayerParityPoseStampCodec.WireBytes + 4 + 4 + 4 + 4 + 4 + 1 + 4 + 2 + 2 + 2 + 4;

        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        /// <summary>Why a body was refused. Values are pinned: appended, never renumbered.</summary>
        internal enum Fault : byte
        {
            None = 0,
            WrongLength = 1,
            UnsupportedVersion = 2,
            ZeroOrigin = 3,
            ZeroEpoch = 4,
            ZeroNonce = 5,
            ZeroSequence = 6,
            BadPoseStamp = 7,
            NonFinite = 8,
            BadFlags = 9,
            BadLevel = 10,
            BadText = 11,
            OverheadMismatch = 12,
            Truncated = 13
        }

        /// <summary>One valid frame. Immutable.</summary>
        internal sealed class Frame
        {
            internal Frame(
                ulong origin, ulong sessionEpoch, ulong transportNonce, ulong sequence,
                uint poseSequence, byte ownerKind, uint actionSequence,
                int animState, int itemType, int globalState, float directionX, float directionY,
                bool hasOverhead, string overheadItemJson,
                bool isInDungeon, int dungeonLevel, string dungeonPresetName,
                bool controlEnabled, string zoneId, string subZoneId)
            {
                Origin = origin;
                SessionEpoch = sessionEpoch;
                TransportNonce = transportNonce;
                Sequence = sequence;
                PoseSequence = poseSequence;
                OwnerKind = ownerKind;
                ActionSequence = actionSequence;
                AnimState = animState;
                ItemType = itemType;
                GlobalState = globalState;
                DirectionX = directionX;
                DirectionY = directionY;
                HasOverhead = hasOverhead;
                OverheadItemJson = overheadItemJson ?? string.Empty;
                IsInDungeon = isInDungeon;
                DungeonLevel = dungeonLevel;
                DungeonPresetName = dungeonPresetName ?? string.Empty;
                ControlEnabled = controlEnabled;
                ZoneId = zoneId ?? string.Empty;
                SubZoneId = subZoneId ?? string.Empty;
            }

            internal ulong Origin { get; }
            internal ulong SessionEpoch { get; }
            internal ulong TransportNonce { get; }
            internal ulong Sequence { get; }
            internal uint PoseSequence { get; }
            internal byte OwnerKind { get; }
            internal uint ActionSequence { get; }
            internal int AnimState { get; }
            internal int ItemType { get; }
            internal int GlobalState { get; }
            internal float DirectionX { get; }
            internal float DirectionY { get; }
            internal bool HasOverhead { get; }
            internal string OverheadItemJson { get; }
            internal bool IsInDungeon { get; }
            internal int DungeonLevel { get; }
            internal string DungeonPresetName { get; }
            internal bool ControlEnabled { get; }
            internal string ZoneId { get; }
            internal string SubZoneId { get; }
        }

        /// <summary>
        /// The one rule set, applied by Encode before a frame is written and by TryDecode after one is read. It does
        /// not judge the sender, the session or the sequence order: that is the receiver's decision.
        /// </summary>
        internal static Fault Validate(Frame frame)
        {
            if (frame == null) return Fault.WrongLength;
            if (frame.Origin == 0UL) return Fault.ZeroOrigin;
            if (frame.SessionEpoch == 0UL) return Fault.ZeroEpoch;
            if (frame.TransportNonce == 0UL) return Fault.ZeroNonce;
            if (frame.Sequence == 0UL) return Fault.ZeroSequence;
            if (!PlayerParityPoseStampCodec.IsValid(frame.PoseSequence, frame.OwnerKind)) return Fault.BadPoseStamp;
            if (!IsBoundedCoordinate(frame.DirectionX) || !IsBoundedCoordinate(frame.DirectionY)) return Fault.NonFinite;
            if (frame.DungeonLevel < -1 || frame.DungeonLevel > MaxRuntimeInteger) return Fault.BadLevel;
            if (frame.ZoneId.Length > MaxZoneChars || frame.SubZoneId.Length > MaxSubZoneChars ||
                frame.DungeonPresetName.Length > MaxDungeonPresetChars ||
                frame.OverheadItemJson.Length > MaxOverheadChars)
                return Fault.BadText;
            if (frame.HasOverhead != (frame.OverheadItemJson.Length > 0)) return Fault.OverheadMismatch;
            return Fault.None;
        }

        /// <summary>
        /// Builds the body, or null when any field is outside the rules above or the body would exceed
        /// <see cref="MaxBodyBytes"/> (the sender then sends nothing).
        /// </summary>
        internal static byte[] Encode(Frame frame)
        {
            if (Validate(frame) != Fault.None) return null;
            try
            {
                byte[] zone = StrictUtf8.GetBytes(frame.ZoneId);
                byte[] subZone = StrictUtf8.GetBytes(frame.SubZoneId);
                byte[] preset = StrictUtf8.GetBytes(frame.DungeonPresetName);
                byte[] overhead = StrictUtf8.GetBytes(frame.OverheadItemJson);
                long total = (long)FixedPrefixBytes + zone.Length + subZone.Length + preset.Length + overhead.Length;
                if (zone.Length > ushort.MaxValue || subZone.Length > ushort.MaxValue ||
                    preset.Length > ushort.MaxValue || total > MaxBodyBytes)
                    return null;

                using (var stream = new MemoryStream((int)total))
                using (var writer = new BinaryWriter(stream, StrictUtf8))
                {
                    writer.Write(Version);
                    writer.Write(frame.Origin);
                    writer.Write(frame.SessionEpoch);
                    writer.Write(frame.TransportNonce);
                    writer.Write(frame.Sequence);
                    PlayerParityPoseStampCodec.Write(writer, frame.PoseSequence, frame.OwnerKind, frame.ActionSequence);
                    writer.Write(frame.AnimState);
                    writer.Write(frame.ItemType);
                    writer.Write(frame.GlobalState);
                    writer.Write(frame.DirectionX);
                    writer.Write(frame.DirectionY);
                    byte flags = 0;
                    if (frame.HasOverhead) flags |= FlagHasOverhead;
                    if (frame.IsInDungeon) flags |= FlagInDungeon;
                    if (frame.ControlEnabled) flags |= FlagControlEnabled;
                    writer.Write(flags);
                    writer.Write(frame.DungeonLevel);
                    writer.Write((ushort)zone.Length);
                    writer.Write(zone);
                    writer.Write((ushort)subZone.Length);
                    writer.Write(subZone);
                    writer.Write((ushort)preset.Length);
                    writer.Write(preset);
                    writer.Write((uint)overhead.Length);
                    writer.Write(overhead);
                    writer.Flush();
                    return stream.ToArray();
                }
            }
            catch (EncoderFallbackException)
            {
                return null;
            }
        }

        /// <summary>Reads one body. Any rule that fails refuses the whole frame before a field is used.</summary>
        internal static bool TryDecode(byte[] body, out Frame frame, out Fault fault)
        {
            frame = null;
            if (body == null || body.Length < FixedPrefixBytes || body.Length > MaxBodyBytes)
            {
                fault = Fault.WrongLength;
                return false;
            }

            if (body[0] != Version)
            {
                fault = Fault.UnsupportedVersion;
                return false;
            }

            try
            {
                using (var stream = new MemoryStream(body, false))
                using (var reader = new BinaryReader(stream, StrictUtf8))
                {
                    reader.ReadByte();
                    ulong origin = reader.ReadUInt64();
                    ulong epoch = reader.ReadUInt64();
                    ulong nonce = reader.ReadUInt64();
                    ulong sequence = reader.ReadUInt64();
                    if (origin == 0UL) { fault = Fault.ZeroOrigin; return false; }
                    if (epoch == 0UL) { fault = Fault.ZeroEpoch; return false; }
                    if (nonce == 0UL) { fault = Fault.ZeroNonce; return false; }
                    if (sequence == 0UL) { fault = Fault.ZeroSequence; return false; }
                    if (!PlayerParityPoseStampCodec.TryRead(
                            reader, out uint poseSequence, out byte ownerKind, out uint actionSequence))
                    {
                        fault = Fault.BadPoseStamp;
                        return false;
                    }

                    int animState = reader.ReadInt32();
                    int itemType = reader.ReadInt32();
                    int globalState = reader.ReadInt32();
                    float directionX = reader.ReadSingle();
                    float directionY = reader.ReadSingle();
                    if (!IsBoundedCoordinate(directionX) || !IsBoundedCoordinate(directionY))
                    {
                        fault = Fault.NonFinite;
                        return false;
                    }

                    byte flags = reader.ReadByte();
                    if ((flags & ~KnownFlags) != 0)
                    {
                        fault = Fault.BadFlags;
                        return false;
                    }

                    int dungeonLevel = reader.ReadInt32();
                    if (dungeonLevel < -1 || dungeonLevel > MaxRuntimeInteger)
                    {
                        fault = Fault.BadLevel;
                        return false;
                    }

                    if (!TryReadText(reader, stream, reader.ReadUInt16(), MaxZoneChars, out string zone) ||
                        !TryReadText(reader, stream, reader.ReadUInt16(), MaxSubZoneChars, out string subZone) ||
                        !TryReadText(reader, stream, reader.ReadUInt16(), MaxDungeonPresetChars, out string preset) ||
                        !TryReadText(reader, stream, reader.ReadUInt32(), MaxOverheadChars, out string overhead))
                    {
                        fault = Fault.BadText;
                        return false;
                    }

                    if (stream.Position != stream.Length)
                    {
                        fault = Fault.WrongLength;
                        return false;
                    }

                    var candidate = new Frame(
                        origin, epoch, nonce, sequence, poseSequence, ownerKind, actionSequence,
                        animState, itemType, globalState, directionX, directionY,
                        (flags & FlagHasOverhead) != 0, overhead,
                        (flags & FlagInDungeon) != 0, dungeonLevel, preset,
                        (flags & FlagControlEnabled) != 0, zone, subZone);
                    fault = Validate(candidate);
                    if (fault != Fault.None) return false;
                    frame = candidate;
                    return true;
                }
            }
            catch (EndOfStreamException)
            {
                fault = Fault.Truncated;
                return false;
            }
            catch (IOException)
            {
                fault = Fault.Truncated;
                return false;
            }
        }

        // A length that runs past the body is refused before any byte is read or allocated.
        private static bool TryReadText(
            BinaryReader reader, MemoryStream stream, uint byteLength, int maxChars, out string text)
        {
            text = null;
            long remaining = stream.Length - stream.Position;
            if (byteLength > remaining || byteLength > (uint)maxChars * 3U) return false;
            byte[] raw = reader.ReadBytes((int)byteLength);
            if (raw.Length != (int)byteLength) return false;
            try
            {
                string decoded = StrictUtf8.GetString(raw);
                if (decoded.Length > maxChars) return false;
                text = decoded;
                return true;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }

        private static bool IsBoundedCoordinate(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value) &&
                value >= -MaxCoordinate && value <= MaxCoordinate;
        }
    }
}
