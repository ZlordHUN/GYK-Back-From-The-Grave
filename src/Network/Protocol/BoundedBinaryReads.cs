using System;
using System.IO;

namespace GraveyardKeeperCoop.Network
{
    /// <summary>
    /// Bounded forms of the two <see cref="BinaryReader"/> reads whose
    /// allocation follows a length the peer declares. On the net46/Mono runtime
    /// <c>ReadString</c> sizes its string builder from the declared 7-bit length
    /// whenever the first 128-byte chunk does not finish the string, so a field
    /// of a few bytes can ask for about 4 GiB of characters; <c>ReadBytes</c>
    /// allocates the full count before reading.
    /// These check the declared length against the bytes left in the stream
    /// first and then read exactly as <see cref="BinaryReader"/> does, so valid
    /// input decodes to the same values and leaves the stream at the same place.
    /// </summary>
    internal static class BoundedBinaryReads
    {
        /// <summary>
        /// <see cref="BinaryReader.ReadString"/>, refused with an
        /// <see cref="EndOfStreamException"/> when the declared byte length
        /// exceeds the bytes left, before any of the string's bytes are read or
        /// anything is allocated for them. A refused read, a negative length or
        /// a malformed length prefix leaves the stream where the string began.
        /// A stream that cannot seek is read unchecked, as before.
        /// </summary>
        internal static string ReadString(BinaryReader reader)
        {
            if (reader == null)
                throw new ArgumentNullException(nameof(reader));
            Stream stream = reader.BaseStream;
            if (stream != null && stream.CanSeek)
            {
                long start = stream.Position;
                int length;
                long remaining;
                try
                {
                    length = Read7BitEncodedLength(reader);
                    remaining = stream.Length - stream.Position;
                }
                finally
                {
                    stream.Position = start;
                }
                if (length < 0)
                    throw new IOException("Invalid string length " + length + ".");
                if (length > remaining)
                    throw new EndOfStreamException(
                        "String length " + length + " exceeds the " + remaining + " bytes left.");
            }
            return reader.ReadString();
        }

        /// <summary>
        /// The most UTF-8 bytes one decoded character can take. A
        /// <see cref="BinaryReader"/> decodes a string with the UTF-8 encoding:
        /// a three-byte sequence is one character, a four-byte sequence is two,
        /// and an invalid run of up to three bytes becomes one replacement
        /// character. So a string of <c>n</c> characters is at most <c>3n</c> bytes.
        /// </summary>
        internal const int MaxUtf8BytesPerChar = 3;

        /// <summary>
        /// Reads a length-prefixed string that may hold at most
        /// <paramref name="maxChars"/> characters. A declared byte length above
        /// <c>3 * maxChars</c>, or above the bytes left, is refused before any of
        /// the string is read or allocated. A decoded string longer than
        /// <paramref name="maxChars"/> is refused after it is read. A negative or
        /// malformed prefix is refused too. A refused read returns false and
        /// leaves the stream where the string began. It needs a seekable stream
        /// and assumes UTF-8, the default encoding of the readers that receive
        /// the protocol's frames; a stream that cannot seek is refused.
        /// </summary>
        internal static bool TryReadString(BinaryReader reader, int maxChars, out string value)
        {
            value = null;
            if (reader == null)
                throw new ArgumentNullException(nameof(reader));
            Stream stream = reader.BaseStream;
            if (maxChars < 0 || stream == null || !stream.CanSeek)
                return false;
            long start = stream.Position;
            int length;
            long remaining;
            try
            {
                length = Read7BitEncodedLength(reader);
                remaining = stream.Length - stream.Position;
            }
            catch (EndOfStreamException)
            {
                stream.Position = start;
                return false;
            }
            catch (FormatException)
            {
                stream.Position = start;
                return false;
            }
            stream.Position = start;
            long maxBytes = (long)maxChars * MaxUtf8BytesPerChar;
            if (length < 0 || length > maxBytes || length > remaining)
                return false;
            string decoded = reader.ReadString();
            if (decoded.Length > maxChars)
            {
                stream.Position = start;
                return false;
            }
            value = decoded;
            return true;
        }

        /// <summary>
        /// <see cref="BinaryReader.ReadBytes"/>, which already returns fewer bytes
        /// when the stream ends early; this reads at most the bytes left, so the
        /// result is the same but nothing larger is allocated.
        /// </summary>
        internal static byte[] ReadBytes(BinaryReader reader, int count)
        {
            if (reader == null)
                throw new ArgumentNullException(nameof(reader));
            Stream stream = reader.BaseStream;
            if (count > 0 && stream != null && stream.CanSeek)
            {
                long remaining = Math.Max(0L, stream.Length - stream.Position);
                if (count > remaining)
                    count = (int)remaining;
            }
            return reader.ReadBytes(count);
        }

        // The encoding BinaryReader.ReadString reads its length with.
        private static int Read7BitEncodedLength(BinaryReader reader)
        {
            int value = 0;
            int shift = 0;
            byte part;
            do
            {
                if (shift == 5 * 7)
                    throw new FormatException("Too many bytes in what should have been a 7-bit encoded length.");
                part = reader.ReadByte();
                value |= (part & 0x7F) << shift;
                shift += 7;
            }
            while ((part & 0x80) != 0);
            return value;
        }
    }
}
