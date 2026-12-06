using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer
{
    // Product wiring of the teleport-lock scene probe (decision 86). Only the product compiles this file; the
    // portable suites set ZoneNavSync.ScenePartyProbe themselves. Fails closed when the probe is absent.
    public partial class ZoneNavSync
    {
        static ZoneNavSync()
        {
            ScenePartyProbe = CutsceneSyncPatches.IsScenePartyMemberOf;
            TeleportLockObserved = CutsceneSyncPatches.RecordSceneTeleportLock;
        }
    }
}
