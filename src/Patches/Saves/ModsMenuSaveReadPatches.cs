using System;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The main menu's Mods section reuses the native save menu. Native SaveSlotsMenuGUI.Open reads every save file
    /// (PlatformSpecific.ReadSaveSlots, synchronous) and then redraws, but in Mods mode the redraw shows the loaded
    /// mods and never the saves. Reading them only froze the game (live test: 13 saves, 3.6 s). While that one open
    /// runs in Mods mode, the read is skipped; every other open and every other ReadSaveSlots caller is unchanged.
    /// </summary>
    [HarmonyPatch(typeof(SaveSlotsMenuGUI), nameof(SaveSlotsMenuGUI.Open))]
    internal static class ModsMenuOpenPatches
    {
        internal static bool OpeningModsMenu { get; private set; }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void Open_Prefix()
        {
            OpeningModsMenu = MainMenuPatches.IsModsMode;
        }

        [HarmonyFinalizer]
        public static Exception Open_Finalizer(Exception __exception)
        {
            OpeningModsMenu = false;
            return __exception;
        }
    }

    [HarmonyPatch(typeof(PlatformSpecific), "ReadSaveSlots")]
    internal static class ModsMenuSaveReadPatches
    {
        [HarmonyPrefix]
        public static bool ReadSaveSlots_Prefix()
        {
            if (!ModsMenuOpenPatches.OpeningModsMenu || !MainMenuPatches.IsModsMode) return true;
            CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] Mods section opened without reading the save files");
            return false;
        }
    }
}
