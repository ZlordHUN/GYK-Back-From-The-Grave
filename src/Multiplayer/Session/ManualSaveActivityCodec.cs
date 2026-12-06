using System.IO;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static class ManualSaveActivityCodec
    {
        internal static bool EnsureCoverage() => StateFieldManifest.Validate(StateFieldManifest.ManualSaveActivityPayloadId).Length == 0;
        internal static byte[] Write(bool active)
        {
            if (!EnsureCoverage()) return null;
            using (var writer = new MsgWriter(Op.ManualSaveActivity, 2))
            {
                writer.Write((byte)(active ? 1 : 0));
                return writer.ToArray();
            }
        }
        internal static bool TryRead(ref MsgReader reader, out bool active)
        {
            active = false;
            try
            {
                if (!EnsureCoverage() || reader.Op != Op.ManualSaveActivity || reader.Length != 2 || reader.Remaining != 1) return false;
                byte value = reader.ReadByte();
                if (value > 1 || reader.Remaining != 0 || !EnsureCoverage()) return false;
                active = value == 1;
                return true;
            }
            catch (IOException) { return false; }
        }
    }
}
