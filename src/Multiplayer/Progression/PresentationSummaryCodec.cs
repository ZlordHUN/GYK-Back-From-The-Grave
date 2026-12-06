using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// What the receiver did with one summary a late joiner was sent.
    /// <see cref="Restored"/> is the only outcome that changes a checkpoint.
    /// </summary>
    public enum PresentationSummaryOutcome : byte
    {
        /// <summary>The unset value; never returned.</summary>
        None = 0,

        /// <summary>The summary was checked and restored into the sender's record.</summary>
        Restored = 1,

        /// <summary>The bytes are not one summary, in this form, of a bounded size.</summary>
        Malformed = 2,

        /// <summary>A command of the summary is from another session epoch.</summary>
        WrongEpoch = 3,

        /// <summary>
        /// The envelope names an owner other than the authenticated sender. Only
        /// the owner of a presentation may send its summary, so a relayed one is refused.
        /// </summary>
        NotOwner = 4,

        /// <summary>A command names a session member this machine does not see.</summary>
        NotMember = 5,

        /// <summary>The sender already has an open presentation here.</summary>
        Busy = 6,

        /// <summary>The sender let this presentation or a later one go in this epoch.</summary>
        Replayed = 7,

        /// <summary>The frame limit for the sender is full.</summary>
        Limited = 8,

        /// <summary>The checkpoint refused the list, or the sender has no room in the table.</summary>
        Refused = 9,
    }

    /// <summary>
    /// The byte form of one presentation summary: the list
    /// <see cref="PresentationCheckpointState.TrySummarize"/> writes, with the
    /// owner named in the envelope, so a receiver can tell whose presentation
    /// it restores. It is protocol revision 66 and is not sent yet: no
    /// transport carries it, and the receive path only parses bytes and checks them.
    ///
    /// <code>
    /// byte   version         = 1
    /// u64    ownerSteamId    little-endian, never zero
    /// byte   count           1 to MaximumSummaryCommands
    /// count times:
    ///   u16  frameBytes      little-endian, 1 to PresentationCommandCodec.MaximumFrameBytes
    ///   body one PresentationCommandCodec frame of exactly frameBytes bytes
    /// </code>
    ///
    /// Parsing is strict: the version, the owner, the count, every length and
    /// every frame are checked, each frame must decode and re-encode to the
    /// same bytes, and nothing may be left over. A refused frame yields no
    /// commands and no owner.
    /// </summary>
    public static class PresentationSummaryCodec
    {
        public const byte FormatVersion = 1;

        /// <summary>Version, owner and count.</summary>
        public const int HeaderBytes = sizeof(byte) + sizeof(ulong) + sizeof(byte);

        /// <summary>The largest summary: every command at its largest frame.</summary>
        public const int MaximumBytes =
            HeaderBytes + PresentationCheckpointLimits.MaximumSummaryCommands *
            (sizeof(ushort) + PresentationCommandCodec.MaximumFrameBytes);

        /// <summary>
        /// Writes the summary of <paramref name="commands"/> for an owner. False,
        /// with <paramref name="data"/> null, when the owner is zero, the count is
        /// out of range or a command does not encode.
        /// </summary>
        public static bool TryEncode(
            ulong ownerSteamId,
            PresentationCommand[] commands,
            int count,
            out byte[] data)
        {
            data = null;
            if (ownerSteamId == 0UL || commands == null || count <= 0 ||
                count > commands.Length || count > PresentationCheckpointLimits.MaximumSummaryCommands)
            {
                return false;
            }

            var frames = new byte[count][];
            int total = HeaderBytes;
            for (int index = 0; index < count; index++)
            {
                byte[] frame;
                if (commands[index] == null ||
                    !PresentationCommandCodec.TryEncode(commands[index], out frame) ||
                    frame == null || frame.Length < 1 ||
                    frame.Length > PresentationCommandCodec.MaximumFrameBytes)
                {
                    return false;
                }

                frames[index] = frame;
                total += sizeof(ushort) + frame.Length;
            }

            var buffer = new byte[total];
            int cursor = 0;
            buffer[cursor++] = FormatVersion;
            for (int shift = 0; shift < sizeof(ulong); shift++)
                buffer[cursor++] = (byte)(ownerSteamId >> (8 * shift));
            buffer[cursor++] = (byte)count;
            for (int index = 0; index < count; index++)
            {
                int length = frames[index].Length;
                buffer[cursor++] = (byte)length;
                buffer[cursor++] = (byte)(length >> 8);
                Array.Copy(frames[index], 0, buffer, cursor, length);
                cursor += length;
            }

            data = buffer;
            return true;
        }

        /// <summary>
        /// Parses exactly <paramref name="count"/> bytes at <paramref name="offset"/>.
        /// True only for one whole, well-formed summary that fits
        /// <paramref name="commands"/>; then the owner and the number of commands
        /// are given and the commands are written. Otherwise nothing is written
        /// to <paramref name="commands"/> and the outputs are zero.
        /// </summary>
        public static bool TryDecode(
            byte[] data,
            int offset,
            int count,
            PresentationCommand[] commands,
            out ulong ownerSteamId,
            out int commandCount)
        {
            ownerSteamId = 0UL;
            commandCount = 0;
            if (data == null || commands == null || offset < 0 || count < HeaderBytes ||
                count > MaximumBytes || count > data.Length || offset > data.Length - count)
            {
                return false;
            }

            if (data[offset] != FormatVersion)
                return false;

            ulong owner = 0UL;
            for (int shift = 0; shift < sizeof(ulong); shift++)
                owner |= (ulong)data[offset + 1 + shift] << (8 * shift);

            int declared = data[offset + HeaderBytes - 1];
            if (owner == 0UL || declared < 1 ||
                declared > PresentationCheckpointLimits.MaximumSummaryCommands ||
                declared > commands.Length)
            {
                return false;
            }

            int end = offset + count;
            int cursor = offset + HeaderBytes;
            var parsed = new PresentationCommand[declared];
            for (int index = 0; index < declared; index++)
            {
                if (end - cursor < sizeof(ushort))
                    return false;

                int length = data[cursor] | (data[cursor + 1] << 8);
                cursor += sizeof(ushort);
                if (length < 1 || length > PresentationCommandCodec.MaximumFrameBytes ||
                    end - cursor < length)
                {
                    return false;
                }

                PresentationCommand command;
                if (!PresentationCommandCodec.TryDecode(data, cursor, length, out command) || command == null)
                    return false;

                // One form per command: the decoded command must encode to the same bytes.
                byte[] again;
                if (!PresentationCommandCodec.TryEncode(command, out again) || again.Length != length)
                    return false;
                for (int at = 0; at < length; at++)
                {
                    if (again[at] != data[cursor + at])
                        return false;
                }

                parsed[index] = command;
                cursor += length;
            }

            // Nothing may follow the last frame.
            if (cursor != end)
                return false;

            Array.Copy(parsed, commands, declared);
            ownerSteamId = owner;
            commandCount = declared;
            return true;
        }
    }
}
