using System;

namespace GraveyardKeeperCoop.Multiplayer.Ownership
{
    internal static class PersonalBuffFieldBoundary
    {
        internal static bool EnsureCoverage(Type type)
        {
            return type != null && typeof(PlayerBuff).IsAssignableFrom(type) &&
                StateFieldRecordGuard.EnsureCoverage(StateFieldManifest.PlayerBuffPayloadId, type);
        }
    }
}
