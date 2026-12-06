using System;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.UI;

namespace GraveyardKeeperCoop.Features
{
    /// <summary>
    /// Owns the real Save Game -> rename -> reserved native slot route. The menu
    /// generation token prevents a delayed rename confirmation from applying to
    /// a later open of the same SaveSlotsMenuGUI instance.
    /// </summary>
    internal static class ManualSaveNewSaveFlow
    {
        private static readonly object Sync = new object();
        private static SaveSlotsMenuGUI currentMenu;
        private static object currentGeneration = new object();

        internal static void NoteMenuOpened(SaveSlotsMenuGUI menu)
        {
            if (menu == null) return;
            lock (Sync)
            {
                currentMenu = menu;
                currentGeneration = new object();
            }
        }

        internal static void NoteMenuClosed(SaveSlotsMenuGUI menu)
        {
            lock (Sync)
            {
                if (!ReferenceEquals(currentMenu, menu)) return;
                currentMenu = null;
                currentGeneration = new object();
            }
        }

        internal static bool TryCaptureMenuGeneration(SaveSlotsMenuGUI menu,
            out object generation)
        {
            lock (Sync)
            {
                generation = currentGeneration;
                return menu != null && ReferenceEquals(currentMenu, menu);
            }
        }

        internal static bool IsCurrentMenuGeneration(SaveSlotsMenuGUI menu,
            object generation)
        {
            lock (Sync)
            {
                return menu != null && generation != null &&
                    ReferenceEquals(currentMenu, menu) &&
                    ReferenceEquals(currentGeneration, generation);
            }
        }

        internal static bool PromptForNewSave(SaveSlotsMenuGUI menu,
            string defaultName)
        {
            if (!ManualSaveOperationBinding.TryCapture(menu, true,
                    out ManualSaveOperationBinding binding, out string captureError))
            {
                if (TryCaptureMenuGeneration(menu, out _))
                    ShowFailure(captureError);
                return false;
            }

            int confirmationResolved = 0;
            RenameSaveDialog.Show(defaultName,
                onConfirm: customName =>
                {
                    if (Interlocked.Exchange(ref confirmationResolved, 1) != 0)
                        return;
                    if (!binding.IsCurrent(out string currentError))
                    {
                        // The rename window is delayed and a campaign/session
                        // transition must not surface stale UI over the successor
                        // world, even if the same menu instance remains visible.
                        CoopMod.Logger.LogWarning(
                            "[ManualSave] Ignored a stale rename confirmation: " + currentError);
                        return;
                    }

                    ManualSaveNativeWriteCoordinator.Start(binding, customName,
                        (succeeded, savedSlot, error) =>
                        {
                            if (!succeeded)
                            {
                                if (binding.IsCurrent(out _) &&
                                    binding.IsCurrentMenuGeneration())
                                    ShowFailure(error);
                                return;
                            }

                            if (!binding.IsCurrent(out string sidecarError))
                                return;

                            if (binding.UsesMultiplayerNamespace &&
                                !MultiplayerSavePositions.CaptureCurrentSession(
                                    savedSlot, () => binding.IsCurrent(out _)))
                            {
                                // Position capture is intentionally best-effort,
                                // but its guard has already refused stale output.
                                if (!binding.IsCurrent(out sidecarError)) return;
                            }

                            if (!binding.IsCurrent(out _) ||
                                !binding.IsCurrentMenuGeneration())
                                return;
                            MainMenuPatches.IsLoadGameMode = false;
                            MainMenuPatches.IsSaveGameMode = false;
                            MainMenuPatches.IsModsMode = false;
                            MainMenuPatches.WasInGame = false;
                            MainMenuPatches.IsMultiplayerSaveMode = false;
                            menu.Hide(true);
                            GUIElements.me?.ingame_menu?.Open();
                        });
                },
                onCancel: () => Interlocked.Exchange(ref confirmationResolved, 1));
            return true;
        }

        private static void ShowFailure(string error)
        {
            string message = "Manual save failed. The save menu is still open. " +
                (string.IsNullOrWhiteSpace(error) ? "No native save was verified." : error);
            CoopMod.Logger.LogError("[ManualSave] " + message);
            try
            {
                Utils.ChatManager.AddMessage("[System] " + message);
                if (GUIElements.me?.dialog != null)
                    GUIElements.me.dialog.OpenOK(message,
                        new GJCommons.VoidDelegate(() => { }));
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    "[ManualSave] Could not display save failure: " + ex.Message);
            }
        }
    }
}
