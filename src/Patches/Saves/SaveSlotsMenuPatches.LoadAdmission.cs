using HarmonyLib;
using System;
using GraveyardKeeperCoop.Features;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.UI;

namespace GraveyardKeeperCoop.Patches
{
    public partial class SaveSlotsMenuPatches
    {
        // A lobby host start opens the native save menu only to hand its exact
        // selected slot to LoadingGUI; no row is ever shown. While this is set
        // for the menu, the redraw is skipped so the click does not build and
        // lay out slot rows that are hidden immediately afterwards.
        [ThreadStatic] private static SaveSlotsMenuGUI hostStartWarmMenu;

        internal static void BeginHostStartMenuWarmOpen(SaveSlotsMenuGUI menu)
        {
            hostStartWarmMenu = menu;
        }

        internal static void EndHostStartMenuWarmOpen(SaveSlotsMenuGUI menu)
        {
            if (ReferenceEquals(hostStartWarmMenu, menu)) hostStartWarmMenu = null;
        }

        internal static bool IsHostStartMenuWarmOpen(SaveSlotsMenuGUI menu) =>
            menu != null && ReferenceEquals(hostStartWarmMenu, menu);

        [ThreadStatic] internal static long onSelectStartedTicks;

        internal static void NoteOnSelectEntered() =>
            onSelectStartedTicks = System.Diagnostics.Stopwatch.GetTimestamp();

        internal static void LogOnSelectStep(string step)
        {
            if (onSelectStartedTicks == 0L) return;
            long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() -
                onSelectStartedTicks;
            CoopMod.Logger.LogInfo("[MenuTiming] OnSelectSlotPressed " + step + ": " +
                elapsed * 1000L / System.Diagnostics.Stopwatch.Frequency + "ms");
        }

        internal static void ClearOnSelectTiming() => onSelectStartedTicks = 0L;

        /// <summary>
        /// Clear the transient save/load menu state after a completed manual save.
        /// Leaving IsSaveGameMode set would cause a later automatic save to inherit
        /// manual-save naming behavior.
        /// </summary>
        private static void ResetSaveLoadModeAfterSave()
        {
            MainMenuPatches.IsLoadGameMode = false;
            MainMenuPatches.IsSaveGameMode = false;
            MainMenuPatches.IsModsMode = false;
            MainMenuPatches.WasInGame = false;
            MainMenuPatches.IsMultiplayerSaveMode = false;
        }

        // The running campaign's own save slot while this game is in a co-op
        // session; left null otherwise. Implemented in
        // SaveSlotsMenuPatches.CoopNewSave.cs, which source-linked harnesses
        // do not compile; there New Save keeps its name prompt.
        static partial void FindCoopCampaignSlotForNewSave(ref SaveSlotData slot);

        // Same file: asks the host for the save's name, then saves the
        // campaign over its own save under that name. A member's save is made
        // by the host, so a member saves without a prompt.
        static partial void SaveCoopCampaignFromNewSave(SaveSlotsMenuGUI menu,
            SaveSlotData campaignSlot);

        // Same file: the host of a running party picked a save in the in-game
        // Load menu; asks to load it for everyone (PartyReload). Sets handled
        // when that route took the click.
        static partial void TryRouteInGamePartyLoad(SaveSlotsMenuGUI menu,
            SaveSlotData slot, ref bool handled);

        // Saves the running campaign over an existing slot the player picked in the Save Game menu (the plain
        // overwrite, or co-op New Save over the campaign's own save).
        /// <summary>
        /// Where the product marks the save call made by <see cref="SaveOverExistingSlot"/> as the
        /// player's own save from the save menu; a build without it treats it as any other save.
        /// </summary>
        static partial void BeginMenuSaveScope(SaveSlotData slot, ref IDisposable scope);

        private static void SaveOverExistingSlot(SaveSlotsMenuGUI menu, SaveSlotData slot)
        {
            // Every caller is the player's own Save Game selection; anything else writes no slot.
            if (menu == null || slot == null || !MainMenuPatches.IsSaveGameMode)
            {
                CoopMod.Logger.LogWarning(
                    "[SaveSlotsMenuPatch] Did not save over the slot: the save menu is no longer in Save Game mode");
                return;
            }
            bool saveCompletionPending = true;
            ManualSaveIndicatorSync.BeginLocal();

            try
            {
                MainGame.me.save.PrepareForSave();
                CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Called PrepareForSave() - player position: {MainGame.me.save.player_position}");
                slot.linked_save = MainGame.me.save;
                // The player's own save over this row, not an automatic one (the product supplies it).
                IDisposable menuSaveScope = null;
                BeginMenuSaveScope(slot, ref menuSaveScope);
                using (menuSaveScope)
                {
                    PlatformSpecific.SaveGame(slot, MainGame.me.save, delegate(SaveSlotData savedSlot)
                    {
                        try
                        {
                            if (savedSlot == null)
                                return;
                            CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] Game saved successfully, overwriting existing slot");
                            MultiplayerSavePositions.CaptureCurrentSession(savedSlot);

                            ResetSaveLoadModeAfterSave();
                            menu.Hide(true);
                            GUIElements.me.ingame_menu.Open();
                        }
                        finally
                        {
                            if (saveCompletionPending)
                            {
                                saveCompletionPending = false;
                                ManualSaveIndicatorSync.EndLocal();
                            }
                        }
                    });
                }
            }
            catch
            {
                if (saveCompletionPending)
                {
                    saveCompletionPending = false;
                    ManualSaveIndicatorSync.EndLocal();
                }
                throw;
            }
        }

        /// <summary>
        /// Intercepts slot selection to handle Save Game mode and manual saves.
        /// </summary>
        [HarmonyPatch("OnSelectSlotPressed")]
        [HarmonyPrefix]
        public static bool OnSelectSlotPressed_Prefix(SaveSlotsMenuGUI __instance,
            SaveSlotData slot, out IDisposable __state)
        {
            __state = null;
            NoteOnSelectEntered();
            object selectionIntent =
                SaveSystemPatches.CaptureLocalLoadSelectionIntent(__instance);
            CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] OnSelectSlotPressed - IsSaveGameMode={MainMenuPatches.IsSaveGameMode}, IsLoadGameMode={MainMenuPatches.IsLoadGameMode}, slot null={slot == null}");
            if (!SaveSystemPatches.IsLocalLoadSelectionIntentCurrent(
                    __instance, selectionIntent))
                return false;

            if (slot != null &&
                GraveyardKeeperCoop.Multiplayer.Persistence
                    .CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                    slot.filename_no_extension) &&
                GraveyardKeeperCoop.Patches.CheckpointNativeMaterializationPatches
                    .IsDamagedSlot(slot))
            {
                if (!SaveSystemPatches.CancelLocalLoadSelection(
                        __instance, selectionIntent))
                    return false;
                SaveSystemPatches.ReportLocalLoadRefusal(
                    "SaveSlotsMenuGUI.OnSelectSlotPressed",
                    "The selected save is partially deleted and unavailable.",
                    __instance, filename: slot.filename_no_extension);
                return false;
            }

            // A load picked in the running game's Load menu by the host of an
            // online party is a reload for everyone, never an in-place
            // replacement of the running campaign.
            if (MainMenuPatches.IsLoadGameMode && MainGame.game_started &&
                ReceivedSaveLoadCallbackBinding.CurrentDispatch == null)
            {
                bool partyLoad = false;
                TryRouteInGamePartyLoad(__instance, slot, ref partyLoad);
                if (partyLoad)
                {
                    SaveSystemPatches.CancelLocalLoadSelection(__instance, selectionIntent);
                    return false;
                }
            }

            ReceivedSaveLoadCallbackBinding receivedDispatch =
                ReceivedSaveLoadCallbackBinding.CurrentDispatch;
            if (receivedDispatch?.IsReceivedTypedMaterializationBinding == true)
            {
                ManualSaveSlotsGUI receivedManualMenu = ManualSaveSlotsGUI.Instance;
                if (MainMenuPatches.IsSaveGameMode || MainMenuPatches.IsLoadGameMode ||
                    MainMenuPatches.IsMultiplayerSaveMode ||
                    (receivedManualMenu != null && receivedManualMenu.IsInCustomMode()))
                {
                    receivedDispatch.FailIfCurrent(
                        "A received checkpoint cannot enter through a custom save or load mode.");
                    return false;
                }

                if (SaveSystemPatches.TryBlockOnlineCampaignReplacement(
                        "received checkpoint slot selection"))
                {
                    receivedDispatch.FailIfCurrent(
                        "The running online campaign cannot be replaced by this load.");
                    return false;
                }
                if (!SaveSystemPatches.IsLocalLoadSelectionIntentCurrent(
                        __instance, selectionIntent))
                    return false;

                if (!SaveSystemPatches.TryAdmitSelectedSlotForNativeLoad(
                        __instance, slot, out string receivedNativeFolder,
                        out string receivedAdmissionError))
                {
                    receivedDispatch.FailIfCurrent(string.IsNullOrEmpty(
                        receivedAdmissionError)
                        ? "The received checkpoint slot failed native load admission."
                        : receivedAdmissionError);
                    return false;
                }
                if (!SaveSystemPatches.IsLocalLoadSelectionIntentCurrent(
                        __instance, selectionIntent) ||
                    !receivedDispatch.TryAuthorizeReceivedTypedSelection(
                        __instance, slot, slot?.filename_no_extension,
                        receivedNativeFolder, out _))
                    return false;

                // Keep the real vanilla LoadingGUI callback path so the exact
                // dispatch binding is captured by LoadingGuiSyncPatch. Do not
                // create a LocalHost claim or selection surrogate here.
                return true;
            }

            // Check if we're in Save Game mode (either new save or overwrite existing)
            if (MainMenuPatches.IsSaveGameMode)
            {
                if (!SaveSystemPatches.CancelLocalLoadSelection(
                        __instance, selectionIntent))
                    return false;
                selectionIntent = SaveSystemPatches.CaptureLocalLoadSelectionIntent(__instance);
                bool canUseSave = CampaignSaveManifestPatches.CanUseSave(MainGame.me?.save);
                if (!SaveSystemPatches.IsLocalLoadSelectionIntentCurrent(
                        __instance, selectionIntent))
                    return false;
                if (!canUseSave)
                {
                    CampaignSaveManifestPatches.ReportRefusal("selecting a save slot");
                    return false;
                }
                SaveSlotData coopCampaignSlot = null;
                if (slot == null)
                    FindCoopCampaignSlotForNewSave(ref coopCampaignSlot);
                if (slot == null && coopCampaignSlot != null)
                {
                    // A separate save made in a co-op session holds only the
                    // world, and an online load refuses it (no character
                    // records). New Save there saves the running campaign over
                    // its own save, with every player's character, under the
                    // name the host types (user decisions 2026-12-03).
                    CoopMod.Logger.LogInfo(
                        "[SaveSlotsMenuPatch] New Save in a co-op session saves the running campaign over its own save, " +
                        "so every player's character is saved with it: " + coopCampaignSlot.filename_no_extension);
                    SaveCoopCampaignFromNewSave(__instance, coopCampaignSlot);
                }
                else if (slot == null)
                {
                    CoopMod.Logger.LogInfo("[SaveSlotsMenuPatch] Save Game mode - prompting for save name");
                    string defaultName = System.DateTime.Now.ToString("HH:mm, dd MMM yyyy") + " - Manual";
                    ManualSaveNewSaveFlow.PromptForNewSave(__instance, defaultName);
                }
                else
                {
                    CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Save Game mode - overwriting existing slot: {slot.real_time}");
                    SaveOverExistingSlot(__instance, slot);
                }

                // Prevent original method from running (which would load the game instead).
                return false;
            }

            ManualSaveSlotsGUI manualSaveMenu = ManualSaveSlotsGUI.Instance;
            bool isManualSaveCreation =
                manualSaveMenu != null &&
                manualSaveMenu.IsInCustomMode() &&
                manualSaveMenu.IsForSaving;
            bool blocked = !isManualSaveCreation &&
                SaveSystemPatches.TryBlockOnlineCampaignReplacement(
                    "SaveSlotsMenuGUI.OnSelectSlotPressed");
            if (!SaveSystemPatches.IsLocalLoadSelectionIntentCurrent(
                    __instance, selectionIntent))
                return false;
            if (blocked)
            {
                if (!SaveSystemPatches.CancelLocalLoadSelection(
                        __instance, selectionIntent))
                    return false;
                // Reject before vanilla hides the menu or opens LoadingGUI. The
                // deeper OnNewGame/OnLoadSlot/LoadGame prefixes are backstops,
                // not UI cleanup points.
                if (manualSaveMenu != null && manualSaveMenu.IsInCustomMode())
                {
                    manualSaveMenu.ResetToNormalMode();
                    __instance.Hide(true);
                    GUIElements.me?.ingame_menu?.Open();
                }
                return false;
            }

            string nativeSaveFolder = null;
            string admissionError = null;
            bool admitted = isManualSaveCreation ||
                SaveSystemPatches.TryAdmitSelectedSlotForNativeLoad(
                    __instance, slot, out nativeSaveFolder, out admissionError);
            LogOnSelectStep("admission");
            if (!SaveSystemPatches.IsLocalLoadSelectionIntentCurrent(
                    __instance, selectionIntent))
                return false;
            if (!admitted)
            {
                if (!SaveSystemPatches.CancelLocalLoadSelection(
                        __instance, selectionIntent))
                    return false;
                SaveSystemPatches.ReportLocalLoadRefusal(
                    "SaveSlotsMenuGUI.OnSelectSlotPressed", admissionError,
                    loadingStarted: false);
                return false;
            }

            // Route custom manual mode immediately after its gate decision. This
            // makes the saving exemption structural: a stale generic load-mode
            // flag can never redirect an exempted manual save into vanilla load.
            if (manualSaveMenu != null && manualSaveMenu.IsInCustomMode())
            {
                if (!SaveSystemPatches.CancelLocalLoadSelection(
                        __instance, selectionIntent))
                    return false;
                selectionIntent = SaveSystemPatches.CaptureLocalLoadSelectionIntent(__instance);
                CoopMod.Logger.LogInfo(
                    $"[SaveSlotsMenuPatch] Intercepting manual " +
                    $"{(manualSaveMenu.IsForSaving ? "save" : "load")} selection");

                manualSaveMenu.OnSlotSelected(slot);
                if (!SaveSystemPatches.IsLocalLoadSelectionIntentCurrent(
                        __instance, selectionIntent))
                    return false;
                __instance.Hide(true);
                return false;
            }

            bool isInGameLoad = MainMenuPatches.WasInGame && slot != null;
            if (!SaveSystemPatches.CaptureLocalLoadSelection(
                    __instance, slot, nativeSaveFolder, isInGameLoad, selectionIntent))
                return false;
            __state = SaveSystemPatches.EnterLocalHostStartSelectionDispatch(
                __instance, slot);
            object selectedIntent = SaveSystemPatches.CaptureLocalLoadSelectionIntent(__instance);

            // A lobby host start goes straight from this click to the loading
            // screen. Put the black backdrop up in the same frame so the menu
            // cannot show through the loading panel's short fade-in.
            bool backdropShown = __state != null;
            if (backdropShown)
            {
                try { LoadingGUI.ShowBlackBackground(true, false); }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[SaveSlotsMenuPatch] Could not show the loading backdrop: " +
                        ex.Message);
                }
            }

            // If we're in Load Game mode, let the original method run to load the game.
            if (MainMenuPatches.IsLoadGameMode)
            {
                CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] Load Game mode - allowing original load method to run for slot: {(slot != null ? slot.real_time : "NEW GAME")}");
                CoopMod.Logger.LogInfo($"[SaveSlotsMenuPatch] MainGame.loaded_from_scene_main = {MainGame.loaded_from_scene_main}, MainGame.game_started = {MainGame.game_started}");
                if (!SaveSystemPatches.IsLocalLoadSelectionIntentCurrent(
                        __instance, selectedIntent))
                {
                    __state?.Dispose();
                    __state = null;
                    ClearBackdrop(backdropShown);
                    return false;
                }

                // Reset flags before loading (load will change scenes).
                MainMenuPatches.IsLoadGameMode = false;
                MainMenuPatches.IsSaveGameMode = false;
                MainMenuPatches.WasInGame = false;
                MainMenuPatches.IsMultiplayerSaveMode = false;
                LogOnSelectStep("before native");
                return true;
            }

            // Normal Play and other vanilla-origin load routes continue natively.
            LogOnSelectStep("before native");
            return true;
        }

        private static void ClearBackdrop(bool shown)
        {
            if (!shown) return;
            try { LoadingGUI.ShowBlackBackground(false, false); }
            catch (Exception) { }
        }

        [HarmonyPatch("OnSelectSlotPressed")]
        [HarmonyPostfix]
        public static void OnSelectSlotPressed_Postfix(IDisposable __state)
        {
            SaveSlotsMenuPatches.LogOnSelectStep("total");
            SaveSlotsMenuPatches.ClearOnSelectTiming();
            __state?.Dispose();
        }

        [HarmonyPatch("OnSelectSlotPressed")]
        [HarmonyFinalizer]
        public static Exception OnSelectSlotPressed_Finalizer(Exception __exception,
            IDisposable __state)
        {
            __state?.Dispose();
            return __exception;
        }
    }
}
