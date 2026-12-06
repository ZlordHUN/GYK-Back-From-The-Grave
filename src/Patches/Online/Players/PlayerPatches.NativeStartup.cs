using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    public partial class PlayerPatches
    {
        /// <summary>
        /// Keep the legacy saved-position sidecar out of a typed native startup,
        /// whose selected checkpoint already owns the exact local placement.
        /// </summary>
        [HarmonyPatch("SpawnPlayer")]
        [HarmonyPrefix]
        public static void SpawnPlayer_Prefix(bool is_local_player)
        {
            if (NativeStartupRuntimeCoordinator.HasActiveFrame)
            {
                if (!NativeStartupRuntimeCoordinator.TryGetCurrent(
                        out JoinerProfileManager profiles,
                        out object receipt, out _))
                    return;
                if (profiles.IsTypedNativeStartupReceipt(receipt))
                    return;
            }

            if (is_local_player)
                MultiplayerSavePositions.TryApplyLocalPositionForCurrentSlot();
        }
    }
}
