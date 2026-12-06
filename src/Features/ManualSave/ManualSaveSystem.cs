using System;
using GraveyardKeeperCoop.Multiplayer;
using UnityEngine;

namespace GraveyardKeeperCoop.Features
{
    /// <summary>
    /// Provides manual save functionality for the game
    /// </summary>
    public class ManualSaveSystem
    {
        private static ManualSaveSystem _instance;
        public static ManualSaveSystem Instance
        {
            get
            {
                if (_instance == null)
                {
                    _instance = new ManualSaveSystem();
                }
                return _instance;
            }
        }

        public bool IsSaving { get; private set; }

        /// <summary>
        /// Performs a quick save using the game's native save system
        /// </summary>
        public void QuickSave(Action onComplete = null)
        {
            if (IsSaving)
            {
                CoopMod.Logger.LogWarning("[ManualSave] Save already in progress!");
                return;
            }

            IsSaving = true;
            CoopMod.Logger.LogInfo("[ManualSave] Starting native manual save...");
            ManualSaveSlotManager.Instance.CreateManualSaveWithResult(
                (succeeded, savedSlot, error) =>
                {
                    IsSaving = false;
                    if (!succeeded)
                    {
                        CoopMod.Logger.LogError(
                            "[ManualSave] Native save failed: " + error);
                        return;
                    }

                    CoopMod.Logger.LogInfo(
                        "[ManualSave] Verified native save: " +
                        savedSlot.filename_no_extension);
                    onComplete?.Invoke();
                });
        }
    }
}
