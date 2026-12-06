using System.IO;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static class CharacterCosmeticsWireCodec
    {
        internal static byte[] Write(byte[] bytes)
        {
            if (!CharacterCosmeticsState.TryDecode(bytes, out var state)) return null;
            byte[] frozen = state.ToBytes();
            if (frozen == null) return null;
            using (var writer = new MsgWriter(Op.PlayerCosmetics, 12))
            {
                writer.Write((byte)CharacterCosmeticsState.EncodedSize);
                writer.WriteRaw(frozen);
                return writer.ToArray();
            }
        }
        internal static bool TryRead(ref MsgReader reader, out CharacterCosmeticsState state)
        {
            state = null;
            try
            {
                return CharacterCosmeticsState.EnsureCoverage() && reader.Op == Op.PlayerCosmetics &&
                    reader.Length == 12 && reader.Remaining == 11 && reader.ReadByte() == CharacterCosmeticsState.EncodedSize &&
                    CharacterCosmeticsState.TryDecode(reader.ReadRawBytes(CharacterCosmeticsState.EncodedSize), out state) && reader.Remaining == 0;
            }
            catch (IOException) { state = null; return false; }
        }
    }
}
