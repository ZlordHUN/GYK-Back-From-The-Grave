using System;
using System.Security.Cryptography;
using System.Text;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Private, unrevisioned custody of one actual null-slot allocator's
    /// SaveSlotData descriptor. The content is not a manifest, source handle,
    /// committed snapshot, or entry/publication capability. WORLD is not
    /// present in this first bounded stage.
    /// </summary>
    internal sealed class NativeBootstrapInitialNativeInfoCapture
    {
        private readonly byte[] infoBytes;
        private readonly byte[] digest;

        internal NativeBootstrapInitialNativeInfoCapture(SaveSlotData exactSlot,
            GameSave exactSave, string exactSlotName, byte[] exactInfoBytes)
        {
            if (exactSlot == null || exactSave == null || exactInfoBytes == null ||
                exactInfoBytes.Length == 0 || string.IsNullOrWhiteSpace(exactSlotName))
                throw new ArgumentException("Exact native bootstrap metadata is required.");

            Slot = exactSlot;
            Save = exactSave;
            SlotName = exactSlotName;
            InfoFormatVersion = NativeBootstrapNativeInfoFormat2.InfoFormatVersion;
            infoBytes = (byte[])exactInfoBytes.Clone();
            using (SHA256 algorithm = SHA256.Create())
                digest = algorithm.ComputeHash(infoBytes);
        }

        internal SaveSlotData Slot { get; }
        internal GameSave Save { get; }
        /// <summary>Slot descriptor frozen while the native allocator owner is current.</summary>
        internal string SlotName { get; }
        internal ushort InfoFormatVersion { get; }
        internal int InfoByteLength => infoBytes.Length;
        internal byte[] CopyInfoBytes() => (byte[])infoBytes.Clone();
        internal byte[] CopyInfoDigest() => (byte[])digest.Clone();

        internal bool MatchesExactInfo(byte[] candidate)
        {
            if (candidate == null || candidate.Length != infoBytes.Length) return false;
            try
            {
                using (SHA256 algorithm = SHA256.Create())
                {
                    byte[] actual = algorithm.ComputeHash(candidate);
                    int difference = 0;
                    for (int i = 0; i < actual.Length; i++)
                        difference |= actual[i] ^ digest[i];
                    return difference == 0;
                }
            }
            catch (Exception) { return false; }
        }
    }
}
