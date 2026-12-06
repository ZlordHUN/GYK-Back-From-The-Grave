using GraveyardKeeperCoop.Multiplayer.Ownership;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Validated, immutable active character appearance. This fixed-width state
    /// is separate from device-local wardrobe presets and never clamps bad data.
    /// </summary>
    internal sealed class CharacterCosmeticsState
    {
        public const int EncodedSize = 10;

        internal static bool EnsureCoverage() => StateFieldRecordGuard.EnsureCoverage(
            StateFieldManifest.CharacterCosmeticsPayloadId, typeof(CharacterCosmeticsState));

        public int PantsColor { get; }
        public int ShirtColor { get; }
        public int HairColor { get; }
        public int SkinTone { get; }
        public int EyeColor { get; }
        public int PantsTone { get; }
        public int ShirtTone { get; }
        public int HairTone { get; }
        public int SkinShade { get; }
        public int EyeTone { get; }

        private CharacterCosmeticsState(int[] values)
        {
            PantsColor = values[0];
            ShirtColor = values[1];
            HairColor = values[2];
            SkinTone = values[3];
            EyeColor = values[4];
            PantsTone = values[5];
            ShirtTone = values[6];
            HairTone = values[7];
            SkinShade = values[8];
            EyeTone = values[9];
        }

        public static bool TryCreate(int[] values, out CharacterCosmeticsState state)
        {
            state = null;
            if (!EnsureCoverage() || values == null || values.Length != EncodedSize)
                return false;

            // Validate the captured values, not a caller-owned array that could
            // change between validation and construction.
            var captured = (int[])values.Clone();
            for (int i = 0; i < captured.Length; i++)
            {
                int maximum = i == 3 ? 5 : 7;
                if (captured[i] < 0 || captured[i] > maximum)
                    return false;
            }

            state = new CharacterCosmeticsState(captured);
            return true;
        }

        public byte[] ToBytes()
        {
            if (!EnsureCoverage()) return null;
            return new[]
            {
                (byte)PantsColor, (byte)ShirtColor, (byte)HairColor,
                (byte)SkinTone, (byte)EyeColor, (byte)PantsTone,
                (byte)ShirtTone, (byte)HairTone, (byte)SkinShade, (byte)EyeTone
            };
        }

        public static bool TryDecode(byte[] bytes, out CharacterCosmeticsState state)
        {
            state = null;
            if (!EnsureCoverage() || bytes == null || bytes.Length != EncodedSize)
                return false;

            var values = new int[EncodedSize];
            for (int i = 0; i < values.Length; i++)
                values[i] = bytes[i];
            return TryCreate(values, out state);
        }
    }
}
