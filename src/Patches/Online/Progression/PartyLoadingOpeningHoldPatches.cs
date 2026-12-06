using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// While the host keeps its loading screen up for players who are still
    /// loading (GameLoadSync.PartyLoadingHold.cs), the game's "game_start"
    /// quest check, which starts the opening scene, and the black-screen fade
    /// that follows it wait. Both run when the loading screen goes away.
    /// Nothing else is held outside that window.
    ///
    /// A player who is not the host skips its own "game_start" check: the only
    /// quest it starts is the opening Red Eye scene, which the host starts and
    /// every other player mirrors. On a save made before that scene finished,
    /// the joiner's check used to start its own copy while the host's waited for
    /// the party, so the scene began under the joiner's loading screen and the
    /// host mirrored the joiner (live 12-06). The joiner's black screen waits for
    /// the host's scene (IntroSyncPatch.JoinerIntro.cs).
    /// </summary>
    [HarmonyPatch]
    public static class PartyLoadingOpeningHoldPatches
    {
        [HarmonyPatch(typeof(QuestSystem), nameof(QuestSystem.CheckKeyQuests))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool HoldOpeningGameStart_Prefix(string key, ref bool __result)
        {
            if (IsGuestOpeningGameStart(key))
            {
                CoopMod.Logger.LogInfo(
                    "[GameLoadSync] Skipped this player's own opening-scene check; the host starts the opening scene.");
                __result = false;
                return false;
            }
            GameLoadSync sync = GameLoadSync.Instance;
            if (sync == null || !sync.TryHoldOpeningGameStartCheck(key)) return true;
            __result = false;
            return false;
        }

        private static bool IsGuestOpeningGameStart(string key)
        {
            if (!string.Equals(key, "game_start", System.StringComparison.Ordinal)) return false;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            return online != null && online.IsOnlineCoopEnabled && !online.IsHost;
        }

        [HarmonyPatch(typeof(LoadingGUI), nameof(LoadingGUI.ShowBlackBackground))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool HoldOpeningBlackFade_Prefix(bool vis)
        {
            if (vis) return true;
            GameLoadSync sync = GameLoadSync.Instance;
            return sync == null || !sync.TryHoldOpeningBlackFade();
        }
    }
}
