using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Hides overhead health bars while no game is running. The player's bar
    /// (GUIElements.overhead) only updates once a game has started, and the
    /// enemy bar template is only hidden when its manager wakes up. With the
    /// normal GUI scale both sit off screen on the main menu; wide-screen mods
    /// that stop the GUI from scaling (Show Me Moar) make them visible there.
    /// Once a game starts, the game sets the player's bar again every frame.
    /// </summary>
    internal static class MainMenuStrayHealthBars
    {
        private static readonly HashSet<int> reported = new HashSet<int>();

        internal static void HideAll(string reason)
        {
            if (MainGame.game_started)
                return;

            GUIElements elements = GUIElements.me;
            if (elements != null)
                Hide(elements.overhead, reason);

            foreach (EnemiesHPBarsManager manager in Resources.FindObjectsOfTypeAll<EnemiesHPBarsManager>())
            {
                if (manager == null || !manager.gameObject.scene.IsValid())
                    continue;

                Hide(manager.enemy_bar_prefab, reason);
            }
        }

        internal static void Hide(OverheadGUI bar, string reason)
        {
            if (bar == null || MainGame.game_started)
                return;

            GameObject go = bar.gameObject;
            if (go == null || !go.activeSelf || !go.scene.IsValid())
                return;

            go.SetActive(false);
            if (reported.Add(go.GetInstanceID()))
            {
                Vector3 pos = go.transform.position;
                CoopMod.Logger?.LogInfo(
                    $"[UI] Hid a health bar shown outside a running game ({reason}): '{PathOf(go.transform)}' at ({pos.x:0.##}, {pos.y:0.##})");
            }
        }

        private static string PathOf(Transform t)
        {
            string path = t.name;
            for (Transform p = t.parent; p != null; p = p.parent)
                path = p.name + "/" + path;
            return path;
        }
    }

    [HarmonyPatch(typeof(MainMenuGUI), nameof(MainMenuGUI.Open))]
    internal static class MainMenuStrayHealthBarOpenPatch
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            MainMenuStrayHealthBars.HideAll("main menu opened");
        }
    }

    [HarmonyPatch(typeof(OverheadGUI), nameof(OverheadGUI.CustomUpdate))]
    internal static class OverheadGUIOutsideGamePatch
    {
        [HarmonyPrefix]
        private static void Prefix(OverheadGUI __instance)
        {
            if (!MainGame.game_started)
                MainMenuStrayHealthBars.Hide(__instance, "no game running");
        }
    }
}
