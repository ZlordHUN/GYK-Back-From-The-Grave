using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Harmony patches for synchronizing WorldGameObject destruction in multiplayer.
    /// When a WGO is destroyed, we notify other players so they can destroy it too.
    /// </summary>
    [HarmonyPatch]
    public static class WGODestructionPatches
    {
        /// <summary>
        /// Prefix patch for WorldGameObject.DestroyMe()
        /// Sends destruction notification to network before the WGO is destroyed
        /// </summary>
        [HarmonyPatch(typeof(WorldGameObject), "DestroyMe")]
        [HarmonyPrefix]
        public static bool DestroyMe_Prefix(WorldGameObject __instance)
        {
            // A guest's Flow_DestroyWGO or Flow_DestroyWGOIfNotNull under a live token goes through the scene write lane, host-first
            // (decision DC). Then the native destroy and this member notice both stay unsent: the host's destroy reaches this guest.
            if (SceneWriteFamilyPatches.DestroyLaneTakes(__instance))
                return false;

            if (__instance == null ||
                __instance.GetComponent<RemoteBuildingPreviewMarker>() != null)
            {
                return true;
            }

            // K-Q4: a station removed by the game's own removal refunds its held materials once; other destroys keep the record.
            var craftSync = CraftSync.Instance;
            if (craftSync != null && !craftSync.RefundStationRecordOnRemoval(__instance))
                return false;

            if (__instance != null && __instance.unique_id != 0)
            {
                WGORegistry.Instance?.Unregister(__instance);
                // Local and remote destroys alike: a snapshot captured before
                // this destroy must not create the object again.
                WGOStateSync.Instance?.NoteDestroyed(__instance.unique_id);
            }

            // Skip if we're processing a remote destruction (to avoid loops)
            if (WGODestructionSync.IsProcessingRemote)
                return true;
            
            // Skip if the WGO has no unique ID (dynamic/temporary objects)
            if (__instance.unique_id == 0)
                return true;
            
            // Skip if not in online coop
            var onlineCoop = OnlineCoopManager.Instance;
            if (onlineCoop == null || !onlineCoop.IsOnlineCoopEnabled)
                return true;
            
            // Notify the sync system
            WGODestructionSync.Instance?.OnLocalWGODestroyed(__instance.unique_id);
            return true;
        }
    }
}
