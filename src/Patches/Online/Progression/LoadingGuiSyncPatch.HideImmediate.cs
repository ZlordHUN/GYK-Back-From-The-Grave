using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    public static partial class LoadingGuiSyncPatch
    {
        public static bool BlockHide => GameLoadSync.Instance != null
            && GameLoadSync.Instance.IsWaitingForSync
            && !GameLoadSync.AllowLoadingHide;

        [HarmonyPatch("HideImmediate")]
        [HarmonyPrefix]
        public static bool HideImmediate_Prefix()
        {
            // HideImmediate has no callback to stash. A terminal owner must
            // release its hide hold before calling it.
            return !BlockHide;
        }
    }
}
