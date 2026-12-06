using System;
using System.IO;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// One fixed RGB tone of the campaign player-identification palette. The same
    /// palette index identifies a player in every presentation surface; the bright
    /// tone is readable text (chat sender names) and the outline tone is the
    /// darker same-hue ring drawn around white overhead nametag text.
    /// </summary>
    internal readonly struct PlayerIdentificationRgb
    {
        public PlayerIdentificationRgb(byte red, byte green, byte blue)
        {
            Red = red;
            Green = green;
            Blue = blue;
        }

        public byte Red { get; }
        public byte Green { get; }
        public byte Blue { get; }

        /// <summary>Uppercase NGUI colour tag body, for example "E64646".</summary>
        public string ToHexRgb()
        {
            return Red.ToString("X2") + Green.ToString("X2") + Blue.ToString("X2");
        }
    }

    /// <summary>
    /// The immutable, versioned identification palette. Indices are persisted and
    /// sent on the wire, so entries must never be reordered or reused for another
    /// hue. The two tones of one entry always describe the same hue.
    /// </summary>
    internal static class PlayerIdentificationPalette
    {
        /// <summary>
        /// Both the wire/record bound and the number of distinct hues. A lobby is
        /// limited to four admitted players, so four entries always remain free for
        /// currently connected characters unless retained offline records fill them.
        /// </summary>
        public const int Capacity = 8;

        private static readonly string[] Names =
        {
            "red", "orange", "lime", "green", "cyan", "blue", "purple", "pink"
        };

        // Bright tones: readable on the dark chat background and against the muted
        // game world. Outline tones: the same hue at reduced value, so white nametag
        // text keeps a dark, saturated separation ring.
        private static readonly byte[] BrightRgb =
        {
            230, 70, 70,
            240, 145, 40,
            155, 220, 60,
            70, 200, 80,
            60, 200, 215,
            90, 140, 250,
            175, 105, 245,
            240, 90, 180
        };

        private static readonly byte[] OutlineRgb =
        {
            128, 35, 35,
            134, 79, 20,
            84, 120, 32,
            38, 110, 44,
            30, 110, 120,
            48, 76, 138,
            96, 58, 135,
            132, 50, 100
        };

        public static bool IsValidIndex(int index)
        {
            return index >= 0 && index < Capacity;
        }

        public static bool TryGetBright(int index, out PlayerIdentificationRgb color)
        {
            color = default(PlayerIdentificationRgb);
            if (!IsValidIndex(index))
                return false;

            int offset = index * 3;
            color = new PlayerIdentificationRgb(
                BrightRgb[offset],
                BrightRgb[offset + 1],
                BrightRgb[offset + 2]);
            return true;
        }

        public static bool TryGetOutline(int index, out PlayerIdentificationRgb color)
        {
            color = default(PlayerIdentificationRgb);
            if (!IsValidIndex(index))
                return false;

            int offset = index * 3;
            color = new PlayerIdentificationRgb(
                OutlineRgb[offset],
                OutlineRgb[offset + 1],
                OutlineRgb[offset + 2]);
            return true;
        }

        /// <summary>Diagnostic name; never parsed or persisted.</summary>
        public static string GetName(int index)
        {
            return IsValidIndex(index) ? Names[index] : "invalid";
        }
    }

    /// <summary>
    /// Validated reference to one palette entry. A profile stores either this
    /// immutable value or no assignment at all; malformed indices are never
    /// clamped to a default.
    /// </summary>
    internal sealed class CharacterIdentificationColor
    {
        private CharacterIdentificationColor(int index)
        {
            Index = index;
        }

        public int Index { get; }

        internal static void WriteProfileTail(BinaryWriter writer, CharacterIdentificationColor color)
        {
            writer.Write(color != null);
            if (color != null)
                writer.Write((byte)color.Index);
        }

        internal static CharacterIdentificationColor ReadProfileTail(BinaryReader reader)
        {
            byte present = reader.ReadByte();
            if (present == 0)
                return null;
            if (present != 1 || !TryCreate(reader.ReadByte(), out var color))
                throw new InvalidDataException("character identification colour is invalid");
            return color;
        }

        public static bool TryCreate(
            int index,
            out CharacterIdentificationColor color)
        {
            color = null;
            if (!PlayerIdentificationPalette.IsValidIndex(index))
                return false;

            color = new CharacterIdentificationColor(index);
            return true;
        }

        public static bool TryCreate(
            CharacterIdentificationColor source,
            out CharacterIdentificationColor color)
        {
            color = null;
            if (source == null)
                return false;
            return TryCreate(source.Index, out color);
        }
    }
}
