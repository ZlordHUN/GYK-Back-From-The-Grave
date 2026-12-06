using System;
using System.IO;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Characters
{
    // These are four ordered shortcut references, not owned inventory items or
    // the toolbelt. Native redraw indexes all four even when an item is absent.
    internal sealed class CharacterToolbarState
    {
        public const int SlotCount = 4;
        public const int MaxItemIdLength = 256;
        public const int MaxEncodedItemIdBytes = MaxItemIdLength * 3;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private readonly string[] slots;

        private CharacterToolbarState(string[] slots)
        {
            this.slots = slots;
        }

        public static bool TryCreate(
            string[] source,
            out CharacterToolbarState state,
            out string error)
        {
            state = null;
            error = string.Empty;
            if (source == null || source.Length != SlotCount)
            {
                error = "character toolbar must contain exactly four slots";
                return false;
            }

            var candidate = (string[])source.Clone();
            for (int i = 0; i < candidate.Length; i++)
            {
                // A fresh native GameSave has four null entries. The existing
                // profile string writer has always serialized those as empty.
                string id = candidate[i] ?? string.Empty;
                if (id.Length > MaxItemIdLength)
                {
                    error = "character toolbar item ID exceeds its bound";
                    return false;
                }
                try
                {
                    StrictUtf8.GetByteCount(id);
                }
                catch (EncoderFallbackException)
                {
                    error = "character toolbar item ID is not valid Unicode";
                    return false;
                }
                candidate[i] = id;
            }

            state = new CharacterToolbarState(candidate);
            return true;
        }

        public string[] ToArray()
        {
            return (string[])slots.Clone();
        }

        public void WriteTo(BinaryWriter writer)
        {
            if (writer == null) throw new ArgumentNullException(nameof(writer));
            writer.Write(SlotCount);
            for (int i = 0; i < SlotCount; i++)
                writer.Write(slots[i]);
        }

        public static CharacterToolbarState ReadFrom(BinaryReader reader)
        {
            if (reader == null) throw new ArgumentNullException(nameof(reader));
            // Reject even legacy empty arrays. No supported profile version
            // omitted this field; padding or truncation would conceal damage.
            if (reader.ReadInt32() != SlotCount)
                throw new InvalidDataException("character toolbar must contain exactly four slots");

            var candidate = new string[SlotCount];
            for (int i = 0; i < SlotCount; i++)
                candidate[i] = ReadBoundedItemId(reader);
            if (!TryCreate(candidate, out CharacterToolbarState state, out string error))
                throw new InvalidDataException(error);
            return state;
        }

        private static string ReadBoundedItemId(BinaryReader reader)
        {
            // BinaryWriter strings use a seven-bit encoded UTF-8 byte length.
            // At most 768 bytes fit our ID bound, hence at most two prefix bytes.
            int first = reader.ReadByte();
            int length = first;
            if ((first & 0x80) != 0)
            {
                int second = reader.ReadByte();
                if (second == 0 || (second & 0x80) != 0)
                    throw new InvalidDataException("character toolbar string length is not canonical");
                length = (first & 0x7f) | (second << 7);
            }
            if (length > MaxEncodedItemIdBytes)
                throw new InvalidDataException("character toolbar encoded item ID exceeds its bound");

            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length)
                throw new EndOfStreamException("character toolbar item ID is truncated");
            try
            {
                return StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("character toolbar item ID is not valid UTF-8", ex);
            }
        }
    }
}
