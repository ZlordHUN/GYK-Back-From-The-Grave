using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using System;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Keeps the native loading bar visible while GameLoadSync is waiting for
    /// all players to finish loading. Without this, the base game hides the
    /// loading bar the moment the local world finishes loading — leaving players
    /// staring at a dark screen (or the world) while sync continues behind the
    /// scenes. By blocking Hide until sync completes, the loading bar carries
    /// our sync-status text and progress instead.
    /// </summary>
    [HarmonyPatch(typeof(LoadingGUI))]
    public static partial class LoadingGuiSyncPatch
    {
        // Load-selection timing, implemented outside the harness-linked
        // sources (LoadingGuiSyncPatch.LoadTiming.cs).
        static partial void LogLoadSelectStep(string step);

        /// <summary>
        /// True only when GameLoadSync wants the native loading bar to stay
        /// up. The prefix blocks the base Hide implementation while this is set.
        /// </summary>
        [HarmonyPatch("Show")]
        [HarmonyPrefix]
        public static bool Show_Prefix(
            ref GJCommons.VoidDelegate on_anim_played)
        {
            LogLoadSelectStep("up to LoadingGUI.Show");
            if (on_anim_played != null)
            {
                GJCommons.VoidDelegate original = on_anim_played;
                Action bound = ReceivedSaveLoadCallbackBinding.BindCurrentLoadingCallback(
                    () => original());
                on_anim_played = bound == null ? null : new GJCommons.VoidDelegate(bound);
            }
            else
            {
                ReceivedSaveLoadCallbackBinding.BindCurrentLoadingCallback(null);
            }

            // A host's lobby startup selection carries its exact menu/slot
            // claim through the delayed LoadingGUI callback. The callback
            // scope is narrower than a pending operation and cannot authorize
            // a direct or reentrant native decoder.
            on_anim_played = LocalHostNativeReadCoordinator.BindLoadingCallback(
                on_anim_played);

            // Let the existing transfer-screen reuse path own its scheduled tick
            // before considering the native already-visible no-op case.
            if (GameLoadSync.Instance?.TryReuseTransferLoadingScreen(on_anim_played) == true)
                return false;

            if (ReceivedSaveLoadCallbackBinding.CurrentDispatch != null &&
                LoadingGUI.is_shown)
            {
                ReceivedSaveLoadCallbackBinding.CurrentDispatch.FailIfCurrent(
                    "The game did not schedule the received campaign load callback.");
                return false;
            }

            return true;
        }

        [HarmonyPatch("Hide")]
        [HarmonyPrefix]
        public static bool Hide_Prefix(ref GJCommons.VoidDelegate on_anim_played)
        {
            if (!BlockHide)
                return true;

            // Stash the callback so GameLoadSync can fire it once sync actually finishes.
            GameLoadSync.Instance?.StashPendingHideCallback(on_anim_played);
            return false;
        }

    }
}
