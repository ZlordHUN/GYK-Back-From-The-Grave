using System;

namespace GraveyardKeeperCoop.Patches
{
    // Kept apart from IntroSyncPatch.cs so source-linked test harnesses, whose
    // Intro and cutscene stand-ins lack these native members, compile the
    // entry points without this part; the partial calls then compile away.
    public partial class IntroSyncPatch
    {
        // A player who joins a new game loads the host's fresh world through the
        // native load path, which clears Intro.need_show_first_intro, so their
        // startup never plays the intro. Once that player's world is running and
        // its startup has finished, the intro plays for them as presentation
        // only, the way the game's own Show Intro flow node replays it: raise the
        // flag, show the intro, and clear the flag when it finishes. Nothing
        // waits on its callback. It ends early when the opening scene starts,
        // which follows the host's own intro.
        private static bool joinerIntroPending;
        private static bool joinerIntroPlaying;
        private static float joinerIntroQueuedAt;
        // After the joiner's intro ends (a skip, usually) and before the host's
        // opening scene arrives, this player's world shows the house it loaded
        // into. Keep the screen black over that gap, as the game does for the host.
        private static bool joinerIntroAwaitingScene;
        private static float joinerIntroAwaitStartedAt;
        private static float joinerIntroSceneSeenAt = -1f;
        private const float JoinerIntroBlackoutMaxSeconds = 20f;
        private const float JoinerIntroSceneSettleSeconds = 0.6f;
        private const float JoinerIntroStartWindowSeconds = 180f;
        private static float joinerIntroBlackoutLimit = JoinerIntroBlackoutMaxSeconds;

        // A save made before the opening Red Eye scene finished starts that
        // scene again at world entry, from the game_start quest check, and the
        // game fades its loading black out 0.15 s later, once the scene has
        // taken the camera into the dark. A player who is not the host does not
        // start the scene; the host's copy arrives a moment later, so that fade
        // showed this player the house first. While the opening quest has not
        // succeeded, that one fade waits for the scene the same way as after a
        // joiner's new-game intro.
        private const string OpeningQuestId = "start";
        private const float LoadedOpeningFadeArmSeconds = 5f;
        private const float LoadedOpeningBlackoutMaxSeconds = 10f;
        private static float loadedOpeningFadeArmedAt = -1f;

        static partial void ArmLoadedWorldOpeningFadeHoldCore()
        {
            loadedOpeningFadeArmedAt = -1f;
            var lobby = GraveyardKeeperCoop.Network.SteamLobbyManager.Instance;
            if (lobby == null || !lobby.IsInLobby || lobby.IsHost ||
                joinerIntroPending || joinerIntroPlaying || joinerIntroAwaitingScene)
                return;
            loadedOpeningFadeArmedAt = UnityEngine.Time.realtimeSinceStartup;
        }

        [HarmonyLib.HarmonyPatch(typeof(LoadingGUI), nameof(LoadingGUI.ShowBlackBackground))]
        [HarmonyLib.HarmonyPrefix]
        private static bool HoldLoadedWorldOpeningFade_Prefix(bool vis, bool animated)
        {
            if (loadedOpeningFadeArmedAt < 0f || vis) return true;
            float armedAt = loadedOpeningFadeArmedAt;
            loadedOpeningFadeArmedAt = -1f;
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (!animated || joinerIntroAwaitingScene ||
                now - armedAt > LoadedOpeningFadeArmSeconds)
                return true;
            try
            {
                var lobby = GraveyardKeeperCoop.Network.SteamLobbyManager.Instance;
                if (lobby == null || !lobby.IsInLobby || lobby.IsHost) return true;
                QuestSystem quests = MainGame.me?.save?.quests;
                if (quests == null || quests.IsQuestSucced(OpeningQuestId)) return true;
                UnityEngine.GameObject black = GUIElements.me?.black_background?.gameObject;
                if (black == null || !black.activeSelf) return true;
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[IntroSyncPatch] Could not check the opening fade: " + ex.Message);
                return true;
            }
            joinerIntroAwaitingScene = true;
            joinerIntroAwaitStartedAt = now;
            joinerIntroSceneSeenAt = -1f;
            joinerIntroBlackoutLimit = LoadedOpeningBlackoutMaxSeconds;
            CoopMod.Logger.LogInfo(
                "[IntroSyncPatch] Holding the black screen until the host's opening scene starts (loaded world)");
            return false;
        }

        static partial void QueueJoinerIntroCore()
        {
            if (joinerIntroPending || joinerIntroPlaying) return;
            joinerIntroPending = true;
            joinerIntroQueuedAt = UnityEngine.Time.realtimeSinceStartup;
            CoopMod.Logger.LogInfo("[IntroSyncPatch] Joiner new-game intro queued");
        }

        static partial void TickJoinerIntroCore(bool startupSettled)
        {
            if (joinerIntroAwaitingScene)
            {
                TickJoinerIntroBlackout();
                return;
            }
            if (joinerIntroPlaying)
            {
                if (CutsceneSyncPatches.IsRunningLocalMirrorCopy())
                    FinishJoinerIntroPresentation("the opening scene started");
                return;
            }
            if (!joinerIntroPending) return;
            if (GraveyardKeeperCoop.Network.SteamLobbyManager.Instance?.IsInLobby != true)
            {
                joinerIntroPending = false;
                return;
            }
            if (!startupSettled || !MainGame.game_started || MainGame.me?.player == null)
            {
                if (UnityEngine.Time.realtimeSinceStartup - joinerIntroQueuedAt > JoinerIntroStartWindowSeconds)
                {
                    joinerIntroPending = false;
                    CoopMod.Logger.LogInfo("[IntroSyncPatch] Joiner intro dropped: the world did not start in time");
                }
                return;
            }
            joinerIntroPending = false;
            if (CutsceneSyncPatches.IsRunningLocalMirrorCopy())
            {
                CoopMod.Logger.LogInfo("[IntroSyncPatch] Joiner intro skipped: the opening scene already started");
                return;
            }
            Intro intro = SkipIntroCutscene.GetIntroInstance();
            if (intro == null || Intro.need_show_first_intro)
            {
                CoopMod.Logger.LogInfo("[IntroSyncPatch] Joiner intro skipped: " +
                    (intro == null ? "no intro object" : "an intro is already showing"));
                return;
            }
            Intro.need_show_first_intro = true;
            joinerIntroPlaying = true;
            // As for the host's intro: a HUD the intro hides comes back when the
            // opening scene returns control (RestoreHudAfterIntro_Postfix).
            newGameIntroActive = true;
            isCallingOriginal = true;
            try
            {
                Intro.ShowIntro(OnJoinerIntroFinished, false, true);
                CoopMod.Logger.LogInfo("[IntroSyncPatch] Playing the new-game intro for this joiner");
            }
            catch (Exception ex)
            {
                joinerIntroPlaying = false;
                Intro.need_show_first_intro = false;
                CoopMod.Logger.LogWarning("[IntroSyncPatch] Joiner intro failed to start: " + ex.Message);
            }
            finally
            {
                isCallingOriginal = false;
            }
        }

        private static void OnJoinerIntroFinished()
        {
            if (!joinerIntroPlaying) return;
            joinerIntroPlaying = false;
            Intro.need_show_first_intro = false;
            CoopMod.Logger.LogInfo("[IntroSyncPatch] Joiner intro finished");
            if (!CutsceneSyncPatches.IsRunningLocalMirrorCopy())
                BeginJoinerIntroBlackout();
        }

        private static void BeginJoinerIntroBlackout()
        {
            try
            {
                LoadingGUI.ShowBlackBackground(true, false);
                joinerIntroAwaitingScene = true;
                joinerIntroAwaitStartedAt = UnityEngine.Time.realtimeSinceStartup;
                joinerIntroSceneSeenAt = -1f;
                joinerIntroBlackoutLimit = JoinerIntroBlackoutMaxSeconds;
                CoopMod.Logger.LogInfo("[IntroSyncPatch] Holding a black screen until the opening scene starts");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[IntroSyncPatch] Joiner intro blackout failed: " + ex.Message);
            }
        }

        private static void TickJoinerIntroBlackout()
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            bool sceneRunning = CutsceneSyncPatches.IsRunningLocalMirrorCopy();
            // The loading screen is still up for the party: the host has not
            // started its opening scene yet, so the wait has not begun.
            if (!sceneRunning &&
                GraveyardKeeperCoop.Multiplayer.GameLoadSync.Instance?.IsPartyLoadingHoldActive == true)
                joinerIntroAwaitStartedAt = now;
            if (sceneRunning && joinerIntroSceneSeenAt < 0f)
                joinerIntroSceneSeenAt = now;
            // Let the scene move the camera and player into the dark before the
            // fade; give up after a bound so a scene that never arrives cannot
            // leave the screen black.
            bool settled = joinerIntroSceneSeenAt >= 0f &&
                now - joinerIntroSceneSeenAt >= JoinerIntroSceneSettleSeconds;
            bool expired = now - joinerIntroAwaitStartedAt >= joinerIntroBlackoutLimit;
            if (!settled && !expired &&
                GraveyardKeeperCoop.Network.SteamLobbyManager.Instance?.IsInLobby == true)
                return;
            EndJoinerIntroBlackout(animated: !expired,
                settled ? "the opening scene started" : "no opening scene arrived in time");
        }

        private static void EndJoinerIntroBlackout(bool animated, string reason)
        {
            joinerIntroAwaitingScene = false;
            joinerIntroSceneSeenAt = -1f;
            try { LoadingGUI.ShowBlackBackground(false, animated); }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[IntroSyncPatch] Joiner intro blackout release failed: " + ex.Message);
            }
            CoopMod.Logger.LogInfo("[IntroSyncPatch] Released the black screen: " + reason);
        }

        private static void FinishJoinerIntroPresentation(string reason)
        {
            CoopMod.Logger.LogInfo("[IntroSyncPatch] Ending joiner intro: " + reason);
            Intro intro = SkipIntroCutscene.GetIntroInstance();
            try
            {
                if (intro != null && intro.gameObject.activeSelf)
                    Intro.OnIntroAnimationFinished();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[IntroSyncPatch] Joiner intro end failed: " + ex.Message);
            }
            OnJoinerIntroFinished();
        }

        static partial void ResetJoinerIntroCore()
        {
            loadedOpeningFadeArmedAt = -1f;
            if (joinerIntroAwaitingScene)
                EndJoinerIntroBlackout(animated: false, "session reset");
            joinerIntroPending = false;
            if (!joinerIntroPlaying) return;
            joinerIntroPlaying = false;
            Intro.need_show_first_intro = false;
        }
    }
}
