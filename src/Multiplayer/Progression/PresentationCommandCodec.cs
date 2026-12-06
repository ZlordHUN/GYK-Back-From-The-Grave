using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// The byte form of one <see cref="PresentationCommand"/>.
    ///
    /// Since protocol revision 59 this frame travels under its own opcode, 129,
    /// in shadow mode: the initiator of a cutscene sends it and a receiver
    /// checkpoints it without applying it. The transport only moves bytes, and
    /// the code that parses peer bytes can be executed by a test that does not
    /// need the game. The layout is a wire contract now: changing it takes a
    /// protocol revision.
    ///
    /// <code>
    /// byte   version         = 1
    /// u64    sessionEpoch    little-endian, never zero
    /// u32    presentationId  little-endian, never zero
    /// u32    sequence        little-endian, never zero
    /// byte   kind            a defined PresentationCommandKind
    /// u16    bodyBytes       little-endian, exactly the bytes that follow
    /// body   the parts PresentationCommandPolicy.GetFields names, in this order:
    ///   Mode      byte        a defined member of the kind's closed list
    ///   Flag      byte        0 or 1
    ///   Id        u16         never zero
    ///   Duration  f32         0..120, not NaN
    ///   Color     4 bytes     red, green, blue, alpha
    ///   Vector    3 x f32     finite
    ///   Actor     i64 uniqueId; u8 n + objId; u8 n + customTag   (n at most 64)
    ///   Name      u8 n + bytes                                    (n at most 64)
    ///   Text      u16 n + bytes                                   (n at most 512)
    ///   Roster    u8 n + n x u64                                  (n 1..4)
    ///   Value     f32         finite, in the kind's range
    ///   Member    u64         little-endian; zero where the target is not a member
    /// </code>
    ///
    /// The rules that matter more than the layout:
    ///
    /// <list type="bullet">
    /// <item>Nothing is trusted before the whole frame is accepted. The declared
    /// body length must account for every remaining byte and the body must be
    /// consumed exactly, so a short frame, a long frame and a trailing byte are
    /// all refused, and on refusal the out value is null.</item>
    /// <item>Peer bytes never throw. Malformed UTF-8, a non-finite float and an
    /// offset outside the buffer are refusals, so a caller needs no handler
    /// around a decode.</item>
    /// <item>There is one form per command. A flag is 0 or 1, strings are strict
    /// UTF-8 and nothing is padded, so a decoded frame encodes back to the same
    /// bytes and two machines cannot hold different bytes for one command.</item>
    /// <item>The sender is not in the frame. It is the authenticated transport
    /// sender, and whether that sender may run the presentation is decided by
    /// the receiver, not here.</item>
    /// </list>
    /// </summary>
    public static class PresentationCommandCodec
    {
        public const byte FrameVersion = 1;

        /// <summary>Version, epoch, presentation, sequence, kind and the body length.</summary>
        public const int HeaderBytes =
            sizeof(byte) + sizeof(ulong) + sizeof(uint) + sizeof(uint) +
            sizeof(byte) + sizeof(ushort);

        /// <summary>
        /// Every part at its largest. No kind carries all of them, so this is a
        /// ceiling, not a size some frame reaches; it is what a receive buffer
        /// and a payload bound can be sized by without knowing the kind.
        /// </summary>
        public const int MaximumBodyBytes =
            sizeof(byte) + sizeof(byte) + sizeof(ushort) + sizeof(float) +
            4 * sizeof(byte) + 3 * sizeof(float) +
            sizeof(long) + 2 * (sizeof(byte) + PresentationCommand.MaximumIdBytes) +
            sizeof(byte) + PresentationCommand.MaximumIdBytes +
            sizeof(ushort) + PresentationCommand.MaximumTextBytes +
            sizeof(byte) + PresentationCommand.MaximumRosterMembers * sizeof(ulong) +
            sizeof(float) + sizeof(ulong);

        /// <summary>
        /// Small enough to travel as a host-command payload as well as under an
        /// opcode of its own; a test compares it with that payload ceiling.
        /// </summary>
        public const int MaximumFrameBytes = HeaderBytes + MaximumBodyBytes;

        /// <summary>
        /// Build the frame of one command. False leaves a null frame; that only
        /// happens for a null command, because a command that exists was
        /// validated when it was built.
        /// </summary>
        public static bool TryEncode(PresentationCommand command, out byte[] frame)
        {
            frame = null;
            if (command == null)
                return false;

            PresentationCommandHeader header = command.Header;
            if (!header.IsValid)
                return false;

            PresentationCommandFields fields = command.Fields;
            byte[] objId = null;
            byte[] customTag = null;
            byte[] name = null;
            byte[] text = null;
            int bodyBytes = 0;

            if ((fields & PresentationCommandFields.Mode) != 0)
                bodyBytes += sizeof(byte);
            if ((fields & PresentationCommandFields.Flag) != 0)
                bodyBytes += sizeof(byte);
            if ((fields & PresentationCommandFields.Id) != 0)
                bodyBytes += sizeof(ushort);
            if ((fields & PresentationCommandFields.Duration) != 0)
                bodyBytes += sizeof(float);
            if ((fields & PresentationCommandFields.Color) != 0)
                bodyBytes += 4 * sizeof(byte);
            if ((fields & PresentationCommandFields.Vector) != 0)
                bodyBytes += 3 * sizeof(float);
            if ((fields & PresentationCommandFields.Actor) != 0)
            {
                objId = PresentationCommand.ToUtf8(command.ObjId);
                customTag = PresentationCommand.ToUtf8(command.CustomTag);
                if (objId == null || customTag == null ||
                    objId.Length > PresentationCommand.MaximumIdBytes ||
                    customTag.Length > PresentationCommand.MaximumIdBytes)
                {
                    return false;
                }

                bodyBytes += sizeof(long) + sizeof(byte) + objId.Length +
                             sizeof(byte) + customTag.Length;
            }

            if ((fields & PresentationCommandFields.Name) != 0)
            {
                name = PresentationCommand.ToUtf8(command.Name);
                if (name == null ||
                    name.Length > PresentationCommand.MaximumIdBytes)
                {
                    return false;
                }

                bodyBytes += sizeof(byte) + name.Length;
            }

            if ((fields & PresentationCommandFields.Text) != 0)
            {
                text = PresentationCommand.ToUtf8(command.Text);
                if (text == null ||
                    text.Length > PresentationCommand.MaximumTextBytes)
                {
                    return false;
                }

                bodyBytes += sizeof(ushort) + text.Length;
            }

            int rosterCount = command.RosterCount;
            if ((fields & PresentationCommandFields.Roster) != 0)
            {
                if (rosterCount <= 0 ||
                    rosterCount > PresentationCommand.MaximumRosterMembers)
                {
                    return false;
                }

                bodyBytes += sizeof(byte) + rosterCount * sizeof(ulong);
            }

            if ((fields & PresentationCommandFields.Value) != 0)
                bodyBytes += sizeof(float);
            if ((fields & PresentationCommandFields.Member) != 0)
                bodyBytes += sizeof(ulong);

            if (bodyBytes > MaximumBodyBytes)
                return false;

            byte[] buffer = new byte[HeaderBytes + bodyBytes];
            int cursor = 0;
            buffer[cursor++] = FrameVersion;
            WriteUInt64(buffer, ref cursor, header.SessionEpoch);
            WriteUInt32(buffer, ref cursor, header.PresentationId);
            WriteUInt32(buffer, ref cursor, header.Sequence);
            buffer[cursor++] = (byte)header.Kind;
            WriteUInt16(buffer, ref cursor, (ushort)bodyBytes);

            if ((fields & PresentationCommandFields.Mode) != 0)
                buffer[cursor++] = command.Mode;
            if ((fields & PresentationCommandFields.Flag) != 0)
                buffer[cursor++] = command.Flag ? (byte)1 : (byte)0;
            if ((fields & PresentationCommandFields.Id) != 0)
                WriteUInt16(buffer, ref cursor, command.Id);
            if ((fields & PresentationCommandFields.Duration) != 0)
                WriteSingle(buffer, ref cursor, command.Duration);
            if ((fields & PresentationCommandFields.Color) != 0)
            {
                buffer[cursor++] = command.Red;
                buffer[cursor++] = command.Green;
                buffer[cursor++] = command.Blue;
                buffer[cursor++] = command.Alpha;
            }

            if ((fields & PresentationCommandFields.Vector) != 0)
            {
                WriteSingle(buffer, ref cursor, command.X);
                WriteSingle(buffer, ref cursor, command.Y);
                WriteSingle(buffer, ref cursor, command.Z);
            }

            if ((fields & PresentationCommandFields.Actor) != 0)
            {
                WriteUInt64(
                    buffer,
                    ref cursor,
                    unchecked((ulong)command.ActorUniqueId));
                buffer[cursor++] = (byte)objId.Length;
                WriteBytes(buffer, ref cursor, objId);
                buffer[cursor++] = (byte)customTag.Length;
                WriteBytes(buffer, ref cursor, customTag);
            }

            if ((fields & PresentationCommandFields.Name) != 0)
            {
                buffer[cursor++] = (byte)name.Length;
                WriteBytes(buffer, ref cursor, name);
            }

            if ((fields & PresentationCommandFields.Text) != 0)
            {
                WriteUInt16(buffer, ref cursor, (ushort)text.Length);
                WriteBytes(buffer, ref cursor, text);
            }

            if ((fields & PresentationCommandFields.Roster) != 0)
            {
                buffer[cursor++] = (byte)rosterCount;
                for (int index = 0; index < rosterCount; index++)
                {
                    WriteUInt64(
                        buffer,
                        ref cursor,
                        command.GetRosterMember(index));
                }
            }

            if ((fields & PresentationCommandFields.Value) != 0)
                WriteSingle(buffer, ref cursor, command.Value);
            if ((fields & PresentationCommandFields.Member) != 0)
                WriteUInt64(buffer, ref cursor, command.MemberId);

            frame = buffer;
            return true;
        }

        /// <summary>Parse a buffer that holds exactly one frame.</summary>
        public static bool TryDecode(byte[] data, out PresentationCommand command)
        {
            return TryDecode(
                data,
                0,
                data == null ? 0 : data.Length,
                out command);
        }

        /// <summary>
        /// Parse one frame occupying exactly <paramref name="count"/> bytes at
        /// <paramref name="offset"/>. True only when the range lies inside the
        /// buffer, the header is valid, the declared body length equals the
        /// bytes that remain, every part the kind names is present and well
        /// formed, nothing is left over and the result passes the same check a
        /// locally built command passes. Otherwise the command is null.
        /// </summary>
        public static bool TryDecode(
            byte[] data,
            int offset,
            int count,
            out PresentationCommand command)
        {
            command = null;

            // Compared as a subtraction so that offset + count cannot overflow.
            if (data == null || offset < 0 || count < HeaderBytes ||
                count > MaximumFrameBytes || offset > data.Length - count)
            {
                return false;
            }

            int cursor = offset;
            int end = offset + count;
            if (data[cursor++] != FrameVersion)
                return false;

            ulong sessionEpoch = ReadUInt64(data, ref cursor);
            uint presentationId = ReadUInt32(data, ref cursor);
            uint sequence = ReadUInt32(data, ref cursor);
            PresentationCommandKind kind = (PresentationCommandKind)data[cursor++];
            int bodyBytes = ReadUInt16(data, ref cursor);

            PresentationCommandHeader header = new PresentationCommandHeader(
                sessionEpoch,
                presentationId,
                sequence,
                kind);
            if (!header.IsValid || bodyBytes != end - cursor)
                return false;

            PresentationCommandFields fields =
                PresentationCommandPolicy.GetFields(kind);
            byte mode = 0;
            bool flag = false;
            ushort id = 0;
            float duration = 0f;
            byte red = 0;
            byte green = 0;
            byte blue = 0;
            byte alpha = 0;
            float x = 0f;
            float y = 0f;
            float z = 0f;
            long actorUniqueId = 0L;
            string objId = "";
            string customTag = "";
            string name = "";
            string text = "";
            ulong[] roster = null;
            float value = 0f;
            ulong memberId = 0UL;

            if ((fields & PresentationCommandFields.Mode) != 0)
            {
                if (end - cursor < sizeof(byte))
                    return false;
                mode = data[cursor++];
            }

            if ((fields & PresentationCommandFields.Flag) != 0)
            {
                if (end - cursor < sizeof(byte))
                    return false;

                // Only the two canonical values: any other byte would decode to
                // "true" and encode back as 1, a second form of one command.
                byte raw = data[cursor++];
                if (raw > 1)
                    return false;
                flag = raw == 1;
            }

            if ((fields & PresentationCommandFields.Id) != 0)
            {
                if (end - cursor < sizeof(ushort))
                    return false;
                id = ReadUInt16(data, ref cursor);
            }

            if ((fields & PresentationCommandFields.Duration) != 0)
            {
                if (end - cursor < sizeof(float))
                    return false;
                duration = ReadSingle(data, ref cursor);
            }

            if ((fields & PresentationCommandFields.Color) != 0)
            {
                if (end - cursor < 4 * sizeof(byte))
                    return false;
                red = data[cursor++];
                green = data[cursor++];
                blue = data[cursor++];
                alpha = data[cursor++];
            }

            if ((fields & PresentationCommandFields.Vector) != 0)
            {
                if (end - cursor < 3 * sizeof(float))
                    return false;
                x = ReadSingle(data, ref cursor);
                y = ReadSingle(data, ref cursor);
                z = ReadSingle(data, ref cursor);
            }

            if ((fields & PresentationCommandFields.Actor) != 0)
            {
                if (end - cursor < sizeof(long))
                    return false;
                actorUniqueId = unchecked((long)ReadUInt64(data, ref cursor));
                if (!TryReadShortString(data, ref cursor, end, out objId) ||
                    !TryReadShortString(data, ref cursor, end, out customTag))
                {
                    return false;
                }
            }

            if ((fields & PresentationCommandFields.Name) != 0 &&
                !TryReadShortString(data, ref cursor, end, out name))
            {
                return false;
            }

            if ((fields & PresentationCommandFields.Text) != 0)
            {
                if (end - cursor < sizeof(ushort))
                    return false;

                int textBytes = ReadUInt16(data, ref cursor);
                if (textBytes > PresentationCommand.MaximumTextBytes ||
                    end - cursor < textBytes)
                {
                    return false;
                }

                text = PresentationCommand.FromUtf8(data, cursor, textBytes);
                if (text == null)
                    return false;
                cursor += textBytes;
            }

            if ((fields & PresentationCommandFields.Roster) != 0)
            {
                if (end - cursor < sizeof(byte))
                    return false;

                int rosterCount = data[cursor++];
                if (rosterCount <= 0 ||
                    rosterCount > PresentationCommand.MaximumRosterMembers ||
                    end - cursor < rosterCount * sizeof(ulong))
                {
                    return false;
                }

                // Sized by a count that was just bounded to four, never by a
                // length a peer chose freely.
                roster = new ulong[rosterCount];
                for (int index = 0; index < rosterCount; index++)
                    roster[index] = ReadUInt64(data, ref cursor);
            }

            if ((fields & PresentationCommandFields.Value) != 0)
            {
                if (end - cursor < sizeof(float))
                    return false;
                value = ReadSingle(data, ref cursor);
            }

            if ((fields & PresentationCommandFields.Member) != 0)
            {
                if (end - cursor < sizeof(ulong))
                    return false;
                memberId = ReadUInt64(data, ref cursor);
            }

            // The body length matched the frame; the parts must match the body.
            if (cursor != end)
                return false;

            return PresentationCommand.TryCreate(
                header,
                mode,
                flag,
                id,
                duration,
                red,
                green,
                blue,
                alpha,
                x,
                y,
                z,
                actorUniqueId,
                objId,
                customTag,
                name,
                text,
                roster,
                value,
                memberId,
                out command);
        }

        private static bool TryReadShortString(
            byte[] buffer,
            ref int cursor,
            int end,
            out string value)
        {
            value = "";
            if (end - cursor < sizeof(byte))
                return false;

            int byteCount = buffer[cursor++];
            if (byteCount > PresentationCommand.MaximumIdBytes ||
                end - cursor < byteCount)
            {
                return false;
            }

            string parsed = PresentationCommand.FromUtf8(buffer, cursor, byteCount);
            if (parsed == null)
                return false;

            cursor += byteCount;
            value = parsed;
            return true;
        }

        private static void WriteBytes(byte[] buffer, ref int cursor, byte[] value)
        {
            Buffer.BlockCopy(value, 0, buffer, cursor, value.Length);
            cursor += value.Length;
        }

        private static void WriteUInt16(byte[] buffer, ref int cursor, ushort value)
        {
            buffer[cursor++] = (byte)(value & 0xFF);
            buffer[cursor++] = (byte)((value >> 8) & 0xFF);
        }

        private static void WriteUInt32(byte[] buffer, ref int cursor, uint value)
        {
            for (int index = 0; index < sizeof(uint); index++)
            {
                buffer[cursor++] = (byte)(value & 0xFFU);
                value >>= 8;
            }
        }

        private static void WriteUInt64(byte[] buffer, ref int cursor, ulong value)
        {
            for (int index = 0; index < sizeof(ulong); index++)
            {
                buffer[cursor++] = (byte)(value & 0xFFUL);
                value >>= 8;
            }
        }

        /// <summary>
        /// Little-endian whatever the machine is. The bit pattern is written as
        /// it is, so negative zero survives and a decoded frame encodes back to
        /// the same bytes.
        /// </summary>
        private static void WriteSingle(byte[] buffer, ref int cursor, float value)
        {
            byte[] bytes = BitConverter.GetBytes(value);
            if (!BitConverter.IsLittleEndian)
                Array.Reverse(bytes);

            Buffer.BlockCopy(bytes, 0, buffer, cursor, sizeof(float));
            cursor += sizeof(float);
        }

        private static ushort ReadUInt16(byte[] buffer, ref int cursor)
        {
            int value = buffer[cursor] | (buffer[cursor + 1] << 8);
            cursor += sizeof(ushort);
            return (ushort)value;
        }

        private static uint ReadUInt32(byte[] buffer, ref int cursor)
        {
            uint value = 0U;
            for (int index = 0; index < sizeof(uint); index++)
                value |= (uint)buffer[cursor++] << (8 * index);
            return value;
        }

        private static ulong ReadUInt64(byte[] buffer, ref int cursor)
        {
            ulong value = 0UL;
            for (int index = 0; index < sizeof(ulong); index++)
                value |= (ulong)buffer[cursor++] << (8 * index);
            return value;
        }

        private static float ReadSingle(byte[] buffer, ref int cursor)
        {
            byte[] bytes = new byte[sizeof(float)];
            Buffer.BlockCopy(buffer, cursor, bytes, 0, sizeof(float));
            if (!BitConverter.IsLittleEndian)
                Array.Reverse(bytes);

            cursor += sizeof(float);
            return BitConverter.ToSingle(bytes, 0);
        }
    }
}
