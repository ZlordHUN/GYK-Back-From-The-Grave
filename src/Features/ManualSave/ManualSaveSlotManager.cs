using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Features
{
    /// <summary>
    /// Manages manual save slots separately from the game's auto-saves
    /// </summary>
    public class ManualSaveSlotManager
    {
        private static ManualSaveSlotManager _instance;
        public static ManualSaveSlotManager Instance
        {
            get
            {
                if (_instance == null)
                {
                    _instance = new ManualSaveSlotManager();
                }
                return _instance;
            }
        }

        private const string MANUAL_SAVE_PREFIX = "manual_save_";
        private const string COOP_MANUAL_SAVE_PREFIX = "coop_manual_save_";
        /// <summary>
        /// Gets manual save slot metadata from the native save folder. Like the
        /// native slot list, this returns .info entries without validating the
        /// separate .dat payload.
        /// </summary>
        public List<SaveSlotData> GetManualSaveSlots()
        {
            List<SaveSlotData> manualSlots = new List<SaveSlotData>();

            try
            {
                // Snapshot the platform-owned folder once so this discovery pass
                // uses one consistent location and never writes to it.
                string saveFolder = PlatformSpecific.GetSaveFolder();
                if (!Directory.Exists(saveFolder))
                {
                    CoopMod.Logger.LogInfo("[ManualSaves] Save directory doesn't exist yet");
                    return manualSlots;
                }

                var files = new List<string>();
                files.AddRange(Directory.GetFiles(saveFolder,
                    MANUAL_SAVE_PREFIX + "*.info", SearchOption.TopDirectoryOnly));
                files.AddRange(Directory.GetFiles(saveFolder,
                    COOP_MANUAL_SAVE_PREFIX + "*.info", SearchOption.TopDirectoryOnly));
                
                foreach (string filePath in files)
                {
                    try
                    {
                        string filename = Path.GetFileNameWithoutExtension(filePath);
                        if (!ManualSavePublication.IsVisibleInDiscovery(saveFolder, filename))
                            continue;

                        string json = File.ReadAllText(filePath);
                        SaveSlotData slot = SaveSlotData.FromJSON(json);
                        
                        if (slot != null)
                        {
                            slot.filename_no_extension = filename;
                            manualSlots.Add(slot);
                            CoopMod.Logger.LogInfo($"[ManualSaves] Loaded slot: {slot.filename_no_extension}");
                        }
                    }
                    catch (Exception ex)
                    {
                        CoopMod.Logger.LogError($"[ManualSaves] Error loading slot {filePath}: {ex.Message}");
                    }
                }

                CoopMod.Logger.LogInfo($"[ManualSaves] Found {manualSlots.Count} manual save slots");
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError($"[ManualSaves] Error reading manual saves: {ex}");
            }

            return manualSlots;
        }

        /// <summary>
        /// Creates a new manual save in the next available slot
        /// </summary>
        public void CreateManualSave(Action<SaveSlotData> onComplete = null)
        {
            CreateManualSaveWithResult((succeeded, savedSlot, error) =>
            {
                if (succeeded)
                {
                    CoopMod.Logger.LogInfo(
                        $"[ManualSaves] Manual save created: {savedSlot.filename_no_extension}");
                    onComplete?.Invoke(savedSlot);
                }
                else
                {
                    CoopMod.Logger.LogError("[ManualSaves] Manual save failed: " + error);
                }
            });
        }

        internal void CreateManualSaveWithResult(
            Action<bool, SaveSlotData, string> onTerminal)
        {
            if (MainGame.me == null || MainGame.me.save == null)
            {
                const string error = "The active game is not loaded.";
                CoopMod.Logger.LogError("[ManualSaves] Cannot save - " + error);
                onTerminal?.Invoke(false, null, error);
                return;
            }

            if (!ManualSaveOperationBinding.TryCapture(null, false,
                    out ManualSaveOperationBinding binding, out string captureError))
            {
                CoopMod.Logger.LogError("[ManualSaves] Save refused: " + captureError);
                onTerminal?.Invoke(false, null, captureError);
                return;
            }

            ManualSaveNativeWriteCoordinator.Start(binding, null, onTerminal);
        }

        /// <summary>
        /// Loads a manual save slot
        /// </summary>
        public void LoadManualSave(SaveSlotData slot, Action onComplete = null)
        {
            try
            {
                if (slot == null)
                {
                    CoopMod.Logger.LogError("[ManualSaves] Cannot load null slot");
                    return;
                }

                // This public method is the mod's only direct LoadGame caller. Gate
                // here instead of skipping PlatformSpecific.LoadGame itself: the
                // platform method is asynchronous and its callers rely on its callback.
                if (SaveSystemPatches.TryBlockOnlineCampaignReplacement(
                        "ManualSaveSlotManager.LoadManualSave"))
                {
                    return;
                }

                if (CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                        slot.filename_no_extension))
                {
                    SaveSystemPatches.ReportLocalLoadRefusal(
                        "ManualSaveSlotManager.LoadManualSave",
                        "Indexed native checkpoints can only be loaded through the " +
                        "admitted local-host startup path.");
                    return;
                }

                if (!SaveSystemPatches.TryAdmitManagedManualLoad(
                        slot, out _, out string admissionError))
                {
                    SaveSystemPatches.ReportLocalLoadRefusal(
                        "ManualSaveSlotManager.LoadManualSave", admissionError);
                    return;
                }

                if (!CampaignSaveManifestPatches.BeginLoad_Prefix())
                    return;

                CoopMod.Logger.LogInfo($"[ManualSaves] Loading manual save: {slot.filename_no_extension}");

                PlatformSpecific.LoadGame(slot, (GameSave loadedSave) =>
                {
                    CoopMod.Logger.LogInfo("[ManualSaves] Manual save loaded successfully");
                    onComplete?.Invoke();
                });
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogError($"[ManualSaves] Error loading manual save: {ex}");
            }
        }

        /// <summary>
        /// Checks if a slot is a manual save (vs auto-save)
        /// </summary>
        public bool IsManualSave(SaveSlotData slot)
        {
            if (slot == null) return false;
            return !string.IsNullOrEmpty(slot.filename_no_extension) &&
                (slot.filename_no_extension.StartsWith(MANUAL_SAVE_PREFIX, StringComparison.Ordinal) ||
                 slot.filename_no_extension.StartsWith(COOP_MANUAL_SAVE_PREFIX, StringComparison.Ordinal));
        }
    }
}
