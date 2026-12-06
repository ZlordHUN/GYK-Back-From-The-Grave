using System;
using System.Collections;
using System.Diagnostics;
using GraveyardKeeperCoop.UI;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Builds the multiplayer screens while the main menu is idle, one per
    /// frame, so the first click on a section does not pay for its UI
    /// construction. The screens are created hidden; no session or lobby is
    /// started here.
    /// </summary>
    internal static class MultiplayerMenuWarmup
    {
        private static bool running;

        internal static void Kick(MainMenuGUI mainMenu)
        {
            if (mainMenu == null || MainGame.game_started ||
                CoopMod.Instance == null || running)
                return;
            running = true;
            try
            {
                CoopMod.Instance.StartCoroutine(Warm(mainMenu));
            }
            catch (Exception exception)
            {
                running = false;
                CoopMod.Logger.LogWarning("[MenuWarmup] could not start: " +
                    exception.GetType().Name + ": " + exception.Message);
            }
        }

        private static IEnumerator Warm(MainMenuGUI mainMenu)
        {
            try
            {
                // Let the menu finish opening and settle its layout first.
                yield return null;
                yield return null;
                if (!StillInMainMenu(mainMenu)) yield break;

                TryCreate("MultiplayerSubMenuGUI", () =>
                {
                    if (MultiplayerSubMenuGUI.Instance == null)
                        MultiplayerSubMenuGUI.Create(mainMenu);
                });
                yield return null;
                if (!StillInMainMenu(mainMenu)) yield break;

                TryCreate("JoinGameGUI", () =>
                {
                    if (JoinGameGUI.Instance == null)
                        JoinGameGUI.Create();
                });
                yield return null;
                if (!StillInMainMenu(mainMenu)) yield break;

                TryCreate("MultiplayerSettingsGUI", () =>
                {
                    if (MultiplayerSettingsGUI.Instance == null)
                        MultiplayerSettingsGUI.CreateInstance();
                });
                yield return null;
                if (!StillInMainMenu(mainMenu)) yield break;

                TryCreate("LobbyGUI", () =>
                {
                    // This runs after the main-menu scene is loaded, so the
                    // lobby has the same lifetime as one created on demand; it
                    // is rebuilt on the next menu open if the scene changed.
                    // Its local save list is read on the Host Game click, not
                    // here (SaveSelectorPanel.DeferLocalSaveReadOnCreate).
                    if (LobbyGUI.Instance == null)
                    {
                        SaveSelectorPanel.DeferLocalSaveReadOnCreate = true;
                        try { LobbyGUI.Create(); }
                        finally { SaveSelectorPanel.DeferLocalSaveReadOnCreate = false; }
                    }
                });
                // The local save list is never read on the idle menu, not even
                // after a session left a new save behind: the read checks every
                // campaign store on one frame (live 12-04: 3.5 s with 11 saves
                // after leaving a lobby). The Host Game click reads it, and only
                // when the saves changed since the last read.
            }
            finally
            {
                running = false;
            }
        }

        private static bool StillInMainMenu(MainMenuGUI mainMenu)
        {
            return mainMenu != null && !MainGame.game_started &&
                mainMenu.gameObject != null && mainMenu.gameObject.activeInHierarchy;
        }

        private static void TryCreate(string name, Action create)
        {
            long started = MenuTiming.Begin();
            try
            {
                create();
            }
            catch (Exception exception)
            {
                CoopMod.Logger.LogWarning("[MenuWarmup] " + name + " failed: " +
                    exception.GetType().Name + ": " + exception.Message);
            }
            finally
            {
                MenuTiming.End("warmup " + name, started);
            }
        }
    }

    /// <summary>
    /// One-line timing for the multiplayer screen entry points. It is
    /// diagnostics-only and never changes menu behaviour.
    /// </summary>
    internal static class MenuTiming
    {
        internal static long Begin()
        {
            return ModConfig.EnableSaveDiagnostics?.Value == true
                ? Stopwatch.GetTimestamp() : 0L;
        }

        internal static void End(string name, long started)
        {
            if (started == 0L || ModConfig.EnableSaveDiagnostics?.Value != true)
                return;
            long elapsed = Stopwatch.GetTimestamp() - started;
            CoopMod.Logger.LogInfo("[MenuTiming] " + name + ": " +
                elapsed * 1000L / Stopwatch.Frequency + "ms");
        }
    }
}
