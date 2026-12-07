using HarmonyLib;
using GraveyardKeeperCoop.Features;
using GraveyardKeeperCoop.LocalCoop;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.UI;
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Patches for SaveSlotsMenuGUI to properly restore cameras when exiting game.
    /// </summary>
    [HarmonyPatch(typeof(SaveSlotsMenuGUI))]
    public partial class SaveSlotsMenuPatches
    {
        [ThreadStatic] private static long menuOpenStartedTicks;

        private static void LogMenuOpenStep(string name)
        {
            if (menuOpenStartedTicks == 0L) return;
            long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() -
                menuOpenStartedTicks;
            CoopMod.Logger.LogInfo("[MenuTiming] SaveSlotsMenuGUI " + name + ": " +
                elapsed * 1000L / System.Diagnostics.Stopwatch.Frequency + "ms");
        }

        internal static void PresentDamagedSlot(GameObject slotObject)
        {
            if (slotObject == null) return;
            foreach (UILabel label in slotObject.GetComponentsInChildren<UILabel>(true))
            {
                string name = label?.name ?? string.Empty;
                if (name == "txt_realtime" || name.IndexOf("realtime",
                        StringComparison.OrdinalIgnoreCase) >= 0)
                    label.text = "[c][FF4444]" +
                        CheckpointNativeMaterializationPatches.DamagedSlotDisplayText +
                        "[-][/c]";
                else if (name == "txt_stats" || name.IndexOf("stats",
                             StringComparison.OrdinalIgnoreCase) >= 0)
                    label.text = CheckpointNativeMaterializationPatches
                        .DamagedSlotDetailsText;
                else if (name == "txt_descr" || name.IndexOf("descr",
                             StringComparison.OrdinalIgnoreCase) >= 0)
                    label.text = "Unavailable";
            }

            foreach (Transform child in slotObject.GetComponentsInChildren<Transform>(true))
                if (child != null && string.Equals(child.name, "delete_button",
                        StringComparison.OrdinalIgnoreCase))
                    child.gameObject.SetActive(false);
        }

        // Store references to the header label and its LocalizedLabel so we can disable/enable (NOT destroy)
        private static UILabel _headerLabel;
        private static LocalizedLabel _headerLocalizedLabel;
        /// <summary>
        /// Patch StopPlayingGame to disable local co-op before leaving to main menu.
        /// </summary>
        [HarmonyPatch("StopPlayingGame")]
        [HarmonyPrefix]
        public static void StopPlayingGame_Prefix()
        {
            var manager = LocalCoopManager.Instance;
            if (manager != null && manager.IsLocalCoopEnabled)
            {
                CoopMod.Logger.LogInfo("[SaveSlotsPatch] StopPlayingGame called - disabling local co-op");
                manager.DisableLocalCoop();
            }
        }


        // Some third-party mods (GYKHelper) clear MainGame.game_started in a
        // SaveSlotsMenuGUI.Open prefix, because the vanilla menu only opens
        // from the main menu. Our Save Game menu opens over a running world,
        // and the manual save refuses to write when no game is running, so a
        // new save from the pause menu always failed. When the menu was
        // opened from a running game in Save Game mode, the game is still
        // running: turn the flag back on. Load Game is left alone; loading a
        // slot restarts the world anyway.
        private static void RestoreRunningGameForSaveMenu()
        {
            if (MainGame.game_started || !MainMenuPatches.IsSaveGameMode ||
                !MainMenuPatches.WasInGame)
                return;
            MainGame game = MainGame.me;
            if (game == null || game.save == null || game.player == null) return;
            MainGame.game_started = true;
            CoopMod.Logger.LogInfo(
                "[SaveSlotsMenuPatch] Another mod marked the game as not running when the save menu opened; restored it so the game can be saved.");
        }

        [HarmonyPatch("Hide")]
        [HarmonyPrefix]
        public static bool Hide_Prefix(SaveSlotsMenuGUI __instance)
        {
            // The lobby host start hands its exact slot to LoadingGUI and then
            // calls Hide on a menu that was never opened. Hiding a hidden menu
            // has no rows to clear; skip the native reposition/buff work that
            // otherwise runs on the click.
            if (__instance != null && !__instance.is_shown) return false;
            return true;
        }

        /// <summary>
        /// Intercepts the Open method to potentially show custom slots
        /// </summary>
        [HarmonyPatch("Open")]
        [HarmonyPrefix]
        public static bool Open_Prefix(SaveSlotsMenuGUI __instance)
        {
            if (IsHostStartMenuWarmOpen(__instance))
            {
                // A lobby host start already holds the exact selected slot and
                // hands it straight to LoadingGUI; this menu is hidden in the
                // same frame, so opening and laying out rows nobody sees is
                // pure click latency.
                CoopMod.Logger.LogInfo(
                    "[SaveSlotsMenuPatch] Host start skips the native save menu open");
                return false;
            }
            menuOpenStartedTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            // Before the slot list is filtered: a mode left over from a co-op game would
            // list only co-op saves in single-player Play.
            MainMenuPatches.ClearMultiplayerSaveModeOutsideSession("save menu");
            NoteLegacyMenuOpened(__instance);
            CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Open_Prefix called - IsModsMode={MainMenuPatches.IsModsMode}, IsLoadGameMode={MainMenuPatches.IsLoadGameMode}");
            
            // Always clean up leftover ModEntry_ objects (they survive Clear() since they're not in _slots)
            var slotsTableField = typeof(SaveSlotsMenuGUI).GetField("_slots_table",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            SimpleUITable slotsTable = slotsTableField?.GetValue(__instance) as SimpleUITable;
            
            if (slotsTable != null)
            {
                var leftoverModEntries = slotsTable.GetComponentsInChildren<Transform>(true)
                    .Where(t => t.name.StartsWith("ModEntry_"))
                    .ToList();
                
                if (leftoverModEntries.Count > 0)
                {
                    CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Cleaning up {leftoverModEntries.Count} leftover mod entries");
                    foreach (var entry in leftoverModEntries)
                    {
                        UnityEngine.Object.DestroyImmediate(entry.gameObject);
                    }
                }
            }
            
            // Re-enable header's LocalizedLabel if we previously disabled it
            // This allows the game to restore the original header text naturally
            if (_headerLocalizedLabel != null && (bool)_headerLocalizedLabel)
            {
                if (!_headerLocalizedLabel.enabled)
                {
                    _headerLocalizedLabel.enabled = true;
                    CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] Re-enabled header LocalizedLabel");
                }
            }
            else if (_headerLabel != null && (bool)_headerLabel && _headerLabel.text == "Mods")
            {
                // Fallback: LocalizedLabel was destroyed by old code - manually reset header text
                _headerLabel.text = "Pick a save slot";
                CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] Manually reset header text (LocalizedLabel was destroyed)");
            }
            
            // Check if ManualSaveSlotsGUI wants to take over
            if (ManualSaveSlotsGUI.Instance != null && ManualSaveSlotsGUI.Instance.IsInCustomMode())
            {
                CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] In custom mode - will intercept slot loading");
            }
            return true;
        }
        
        /// <summary>
        /// After Open completes, log the current flag state
        /// </summary>
        [HarmonyPatch("Open")]
        [HarmonyPostfix]
        public static void Open_Postfix(SaveSlotsMenuGUI __instance)
        {
            LogMenuOpenStep("open total");
            menuOpenStartedTicks = 0L;
            RestoreRunningGameForSaveMenu();
            ManualSaveNewSaveFlow.NoteMenuOpened(__instance);
            CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Open_Postfix - IsLoadGameMode={MainMenuPatches.IsLoadGameMode}, IsSaveGameMode={MainMenuPatches.IsSaveGameMode}, WasInGame={MainMenuPatches.WasInGame}, IsModsMode={MainMenuPatches.IsModsMode}");
            
            // Only modify header when in Mods mode
            // When NOT in Mods mode, Open_Prefix already re-enabled the LocalizedLabel which auto-restores the text
            if (MainMenuPatches.IsModsMode)
            {
                var allLabels = __instance.GetComponentsInChildren<UILabel>(true);
                
                foreach (var label in allLabels)
                {
                    if (label.text != null &&
                        (label.text.Contains("Save") || label.text.Contains("Slot") || label.text.Contains("Pick") || label.text == "Mods"))
                    {
                        _headerLabel = label;
                        
                        // DISABLE (not destroy!) the LocalizedLabel to prevent it from overwriting our text
                        var localizedLabel = label.GetComponent<LocalizedLabel>();
                        if (localizedLabel != null)
                        {
                            _headerLocalizedLabel = localizedLabel; // Store reference for re-enabling later
                            localizedLabel.enabled = false;
                            CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] Disabled header LocalizedLabel");
                        }
                        
                        label.text = "Mods";
                        label.MarkAsChanged();
                        CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] Changed header to 'Mods'");
                        break;
                    }
                }
            }
        }
        
        /// <summary>
        /// Immediately removes ModEntry_ GameObjects and restores the header in the SaveSlotsMenuGUI.
        /// Must be called whenever we leave Mods mode (close, back, ESC) so that other code
        /// cloning the SaveSlotsMenuGUI (e.g. SaveSelectorPanel in LobbyGUI) doesn't pick up stale entries.
        /// </summary>
        private static void CleanupModsEntries(SaveSlotsMenuGUI instance)
        {
            var slotsTableField = typeof(SaveSlotsMenuGUI).GetField("_slots_table",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            SimpleUITable slotsTable = slotsTableField?.GetValue(instance) as SimpleUITable;
            
            if (slotsTable != null)
            {
                var modEntries = slotsTable.GetComponentsInChildren<Transform>(true)
                    .Where(t => t.name.StartsWith("ModEntry_"))
                    .ToList();
                
                if (modEntries.Count > 0)
                {
                    CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Cleaning up {modEntries.Count} mod entries on close");
                    foreach (var entry in modEntries)
                    {
                        UnityEngine.Object.DestroyImmediate(entry.gameObject);
                    }
                }
            }
            
            // Restore header
            if (_headerLocalizedLabel != null && (bool)_headerLocalizedLabel && !_headerLocalizedLabel.enabled)
            {
                _headerLocalizedLabel.enabled = true;
                CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] Re-enabled header LocalizedLabel on close");
            }
            else if (_headerLabel != null && (bool)_headerLabel && _headerLabel.text == "Mods")
            {
                _headerLabel.text = "Pick a save slot";
                CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] Manually reset header text on close");
            }
        }

        /// <summary>
        /// Intercept OnClosePressed to prevent returning to main menu when opened from in-game
        /// </summary>
        [HarmonyPatch("OnClosePressed")]
        [HarmonyPrefix]
        public static bool OnClosePressed_Prefix(SaveSlotsMenuGUI __instance)
        {
            SaveSystemPatches.CancelLocalLoadSelection(__instance);
            ManualSaveNewSaveFlow.NoteMenuClosed(__instance);
            CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] OnClosePressed - WasInGame={MainMenuPatches.WasInGame}");
            
            // If we opened from in-game (pause menu), don't go to main menu
            if (MainMenuPatches.WasInGame)
            {
                CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] Closing save menu and returning to pause menu");
                
                // Clean up mod entries immediately so they don't leak into other UIs
                CleanupModsEntries(__instance);
                
                // Hide the save menu
                __instance.Hide(true);
                
                // Return to the pause menu instead of main menu
                GUIElements.me.ingame_menu.Open();
                CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] Opened pause menu");
                
                // Reset flags
                MainMenuPatches.IsLoadGameMode = false;
                MainMenuPatches.IsSaveGameMode = false;
                MainMenuPatches.IsModsMode = false;
                MainMenuPatches.WasInGame = false;
                MainMenuPatches.IsMultiplayerSaveMode = false;
                
                // Prevent original method from running
                return false;
            }
            
            // Reset flags for main menu case too
            MainMenuPatches.IsLoadGameMode = false;
            MainMenuPatches.IsSaveGameMode = false;
            MainMenuPatches.IsModsMode = false;
            MainMenuPatches.WasInGame = false;
            MainMenuPatches.IsMultiplayerSaveMode = false;
            
            // Clean up mod entries immediately so they don't leak into other UIs
            CleanupModsEntries(__instance);
            
            // Allow original method to run (will open main menu)
            return true;
        }

        /// <summary>
        /// Intercept OnPressedBack (ESC key) to prevent returning to main menu when opened from in-game
        /// </summary>
        [HarmonyPatch("OnPressedBack")]
        [HarmonyPrefix]
        public static bool OnPressedBack_Prefix(SaveSlotsMenuGUI __instance)
        {
            SaveSystemPatches.CancelLocalLoadSelection(__instance);
            ManualSaveNewSaveFlow.NoteMenuClosed(__instance);
            CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] OnPressedBack (ESC) - WasInGame={MainMenuPatches.WasInGame}");
            
            // If we opened from in-game (pause menu), don't go to main menu
            if (MainMenuPatches.WasInGame)
            {
                CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] ESC pressed - returning to pause menu instead of main menu");
                
                // Clean up mod entries immediately so they don't leak into other UIs
                CleanupModsEntries(__instance);
                
                // Hide the save menu
                __instance.Hide(true);
                
                // Return to the pause menu instead of main menu
                GUIElements.me.ingame_menu.Open();
                
                // Reset flags
                MainMenuPatches.IsLoadGameMode = false;
                MainMenuPatches.IsSaveGameMode = false;
                MainMenuPatches.WasInGame = false;
                MainMenuPatches.IsMultiplayerSaveMode = false;
                
                // Prevent original method from running (which would open main menu)
                return false;
            }
            
            // Reset flags for main menu case
            MainMenuPatches.IsLoadGameMode = false;
            MainMenuPatches.IsSaveGameMode = false;
            MainMenuPatches.IsModsMode = false;
            MainMenuPatches.WasInGame = false;
            MainMenuPatches.IsMultiplayerSaveMode = false;
            MainMenuPatches.WasInGame = false;
            
            // Clean up mod entries immediately so they don't leak into other UIs
            CleanupModsEntries(__instance);
            
            // Allow original method to run (will open main menu)
            return true;
        }

        /// <summary>
        /// Intercepts OnSlotsLoaded to filter saves based on multiplayer context.
        /// In multiplayer mode: only show coop saves.
        /// In single-player mode: hide coop saves.
        /// Also handles custom manual save slots mode.
        /// </summary>
        [HarmonyPatch("OnSlotsLoaded")]
        [HarmonyPrefix]
        public static bool OnSlotsLoaded_Prefix(SaveSlotsMenuGUI __instance, ref List<SaveSlotData> slots)
        {
            LogMenuOpenStep("slots callback (" + (slots?.Count ?? 0) + ")");
            // Check if we should show custom manual save slots
            if (ManualSaveSlotsGUI.Instance != null && ManualSaveSlotsGUI.Instance.IsInCustomMode())
            {
                CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] Intercepting slot loading - showing manual saves only");
                
                // Replace only the callback argument. ReadSaveSlots also stores this list
                // internally for filename allocation, so mutating it can make a hidden
                // save's filename look available and cause the next save to overwrite it.
                List<SaveSlotData> customSlots = ManualSaveSlotsGUI.Instance.GetCustomSlots();
                slots = customSlots != null
                    ? new List<SaveSlotData>(customSlots)
                    : new List<SaveSlotData>();
                return true;
            }

            // Filter a copy based on multiplayer context. PlatformSpecific owns the
            // original list and its GetNewSlotFilename implementation relies on every
            // occupied filename remaining in that list, including hidden saves.
            List<SaveSlotData> sourceSlots = slots ?? new List<SaveSlotData>();
            bool useMultiplayerSaves = MainMenuPatches.IsMultiplayerSaveMode ||
                                       MainMenuPatches.IsMultiplayerSaveContextActive();
            if (useMultiplayerSaves)
            {
                // In multiplayer mode: only show coop saves
                slots = sourceSlots.Where(MainMenuPatches.IsMultiplayerSave).ToList();
                CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Multiplayer mode - showing {slots.Count} of {sourceSlots.Count} saves");
            }
            else
            {
                // In single-player mode: hide coop saves
                slots = sourceSlots.Where(s => !MainMenuPatches.IsMultiplayerSave(s)).ToList();
                CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Single-player mode - showing {slots.Count} of {sourceSlots.Count} saves (coop saves hidden)");
            }

            // Let the original method run with filtered slots
            return true;
        }
        
        /// <summary>
        /// Intercept RedrawSlots to replace with mod list if in mods mode.
        /// Uses the game's own _save_slot_prefab as the template (NEVER destroy it!).
        /// </summary>
        [HarmonyPatch("RedrawSlots")]
        [HarmonyPrefix]
        public static bool RedrawSlots_Prefix(SaveSlotsMenuGUI __instance, List<SaveSlotData> slot_datas)
        {
            // The lobby host start opens this menu only to hand its exact
            // selected slot to LoadingGUI; the rows are hidden immediately and
            // must not be built on the click.
            if (IsHostStartMenuWarmOpen(__instance)) return false;
            // Only intercept in Mods mode - let Play, Load Game, Save Game run normally
            if (!MainMenuPatches.IsModsMode)
                return true;
            
            CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] Mods mode - intercepting RedrawSlots");
            
            // Get the slots table
            var slotsTableField = typeof(SaveSlotsMenuGUI).GetField("_slots_table",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            SimpleUITable slotsTable = slotsTableField?.GetValue(__instance) as SimpleUITable;
            
            if (slotsTable == null)
            {
                CoopMod.Logger.LogWarning("[SaveSlotsMenuPatch] Could not find slots table!");
                return false;
            }
            
            // Clean up any existing mod entries from previous calls (RedrawSlots is called 2x per Open)
            var existingModEntries = slotsTable.GetComponentsInChildren<Transform>(true)
                .Where(t => t.name.StartsWith("ModEntry_"))
                .ToList();
            
            if (existingModEntries.Count > 0)
            {
                CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Cleaning {existingModEntries.Count} existing mod entries");
                foreach (var entry in existingModEntries)
                {
                    UnityEngine.Object.DestroyImmediate(entry.gameObject);
                }
            }
            
            // CRITICAL: Use the game's own _save_slot_prefab as template.
            // This is the permanent template stored during Init() - it must NEVER be destroyed.
            // Do NOT use GetComponentsInChildren which could return copies that get destroyed.
            var prefabField = typeof(SaveSlotsMenuGUI).GetField("_save_slot_prefab",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            SaveSlotGUI prefab = prefabField?.GetValue(__instance) as SaveSlotGUI;
            
            if (prefab == null || !(bool)prefab)
            {
                CoopMod.Logger.LogWarning("[SaveSlotsMenuPatch] _save_slot_prefab is null! Cannot create mod entries.");
                return false;
            }
            
            CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Using _save_slot_prefab: {prefab.name}");
            
            // Get scroll view for updating later
            var scrollViewField = typeof(SaveSlotsMenuGUI).GetField("_scroll_view",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            UIScrollView scrollView = scrollViewField?.GetValue(__instance) as UIScrollView;
            
            // Get all loaded plugins
            var plugins = BepInEx.Bootstrap.Chainloader.PluginInfos.Values.ToList();
            CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Found {plugins.Count} loaded mods");
            
            // Create a mod entry for each plugin using the prefab as template
            foreach (var plugin in plugins)
            {
                CreateModEntry(slotsTable.transform, plugin, prefab);
            }
            
            // Reposition the table and scroll view
            slotsTable.Reposition();
            
            if (scrollView != null)
            {
                scrollView.ResetPosition();
                scrollView.UpdateScrollbars(true);
            }
            
            CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Created {plugins.Count} mod entries");
            return false; // Skip original RedrawSlots
        }
        
        /// <summary>
        /// After RedrawSlots completes, hide the New Game slot if in Load Game mode,
        /// or change its label to "New Save" if in Save Game mode.
        /// CRITICAL: Does NOTHING for normal Play mode - leaves it completely untouched.
        /// Uses the game's _slots list (copies only, NOT the prefab) to avoid destroying the template.
        /// </summary>
        [HarmonyPatch("RedrawSlots")]
        [HarmonyPostfix]
        public static void RedrawSlots_Postfix(SaveSlotsMenuGUI __instance, List<SaveSlotData> slot_datas)
        {
            // Skip if in mods mode (handled entirely by Prefix)
            if (MainMenuPatches.IsModsMode)
                return;
            
            // CRITICAL: Do NOTHING for normal Play mode - leave it completely untouched!
            if (!MainMenuPatches.IsLoadGameMode && !MainMenuPatches.IsSaveGameMode)
                return;
            
            // Use the game's own _slots list - this contains only COPIES, not the prefab.
            // This is critical: GetComponentsInChildren would also find _save_slot_prefab,
            // and destroying that breaks everything permanently.
            var slotsField = typeof(SaveSlotsMenuGUI).GetField("_slots",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var slots = slotsField?.GetValue(__instance) as List<SaveSlotGUI>;
            
            if (slots == null || slots.Count == 0)
            {
                CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] Postfix: _slots list is empty, nothing to modify");
                return;
            }
            
            var dataField = typeof(SaveSlotGUI).GetField("_data",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            
            if (MainMenuPatches.IsLoadGameMode)
            {
                CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Load Game mode - hiding New Game slot ({slots.Count} slots in list)");
                
                foreach (var slotGUI in slots)
                {
                    if (slotGUI == null || !(bool)slotGUI) continue;
                    
                    var slotData = dataField?.GetValue(slotGUI) as SaveSlotData;
                    if (CheckpointNativeMaterializationPatches.IsDamagedSlot(slotData))
                        PresentDamagedSlot(slotGUI.gameObject);
                    if (slotData == null)
                    {
                        // This is the "New Game" COPY - hide it, NEVER destroy!
                        slotGUI.gameObject.SetActive(false);
                        CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Hidden New Game slot: {slotGUI.gameObject.name}");
                        break;
                    }
                }
            }
            
            if (MainMenuPatches.IsSaveGameMode)
            {
                CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Save Game mode - renaming New Game to New Save ({slots.Count} slots in list)");
                
                foreach (var slotGUI in slots)
                {
                    if (slotGUI == null || !(bool)slotGUI) continue;
                    
                    var slotData = dataField?.GetValue(slotGUI) as SaveSlotData;
                    if (slotData == null)
                    {
                        var labels = slotGUI.GetComponentsInChildren<UILabel>(true);
                        foreach (var label in labels)
                        {
                            if (label.text.Equals("New Game", StringComparison.OrdinalIgnoreCase) || label.text == "New game")
                            {
                                label.text = "New Save";
                                CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] Changed 'New Game' to 'New Save'");
                            }
                        }
                        break;
                    }
                }
            }
            
            // Update scroll view bounds after modifying slots
            var scrollViewField = typeof(SaveSlotsMenuGUI).GetField("_scroll_view",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            UIScrollView scrollView = scrollViewField?.GetValue(__instance) as UIScrollView;
            
            if (scrollView != null)
            {
                var slotsTableField = typeof(SaveSlotsMenuGUI).GetField("_slots_table",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                SimpleUITable slotsTable = slotsTableField?.GetValue(__instance) as SimpleUITable;
                
                if (slotsTable != null)
                    slotsTable.Reposition();
                
                scrollView.ResetPosition();
                scrollView.UpdateScrollbars(true);
            }
        }

        [HarmonyPatch("Hide")]
        [HarmonyPostfix]
        public static void Hide_Postfix(SaveSlotsMenuGUI __instance)
        {
            NoteLegacyMenuHidden(__instance);
            ManualSaveNewSaveFlow.NoteMenuClosed(__instance);
        }

        /// <summary>
        /// Creates a mod entry in the save slots list by cloning a save slot template
        /// </summary>
        private static void CreateModEntry(Transform parent, BepInEx.PluginInfo plugin, SaveSlotGUI templateSlot)
        {
            if (templateSlot == null)
            {
                CoopMod.Logger.LogWarning($"[SaveSlotsMenuPatch] No template slot available to clone for mod entry");
                return;
            }
            
            // Clone the template slot
            GameObject entryObj = UnityEngine.Object.Instantiate(templateSlot.gameObject, parent);
            entryObj.name = $"ModEntry_{plugin.Metadata.GUID}";
            entryObj.transform.localPosition = Vector3.zero;
            entryObj.transform.localScale = Vector3.one;
            entryObj.SetActive(true);
            
            CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Cloned mod entry: {entryObj.name}, active={entryObj.activeSelf}, parent={parent.name}");
            
            // Remove the SaveSlotGUI component so it doesn't act like a real save slot
            var slotGUI = entryObj.GetComponent<SaveSlotGUI>();
            if (slotGUI != null)
            {
                UnityEngine.Object.DestroyImmediate(slotGUI);
                CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Removed SaveSlotGUI component");
            }
            
            // Find and update the labels
            var labels = entryObj.GetComponentsInChildren<UILabel>(true);
            CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Found {labels.Length} labels in mod entry");
            
            foreach (var label in labels)
            {
                // Remove LocalizedLabel components so they don't reset the text
                var localizedLabel = label.GetComponent<LocalizedLabel>();
                if (localizedLabel != null)
                {
                    UnityEngine.Object.DestroyImmediate(localizedLabel);
                }
                
                // Update label text based on what it was
                if (label.name.Contains("new game") || label.transform.parent.name.Contains("new game"))
                {
                    // This is the main title label - show name + version centered
                    label.text = $"{plugin.Metadata.Name} v{plugin.Metadata.Version}";
                    label.color = Color.white;
                    CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch]   Set title label to: {label.text}");
                }
                else if (label.name.Contains("descr"))
                {
                    // Hide the description/GUID label entirely
                    label.text = "";
                    CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch]   Cleared desc label");
                }
                else
                {
                    // Hide realtime, stats, and any other labels
                    label.text = "";
                    CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch]   Cleared label: {label.name}");
                }
            }
            
            CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Created mod entry for: {plugin.Metadata.Name}");
        }
    }

}
