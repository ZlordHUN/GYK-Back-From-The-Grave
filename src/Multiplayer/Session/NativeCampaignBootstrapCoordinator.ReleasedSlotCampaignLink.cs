using System;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class NativeCampaignBootstrapCoordinator
    {
        // Product only: the harnesses that compile the release do not link the save-menu
        // discovery, so this hook stays out of them.
        static partial void LinkReleasedSlotToCampaign(SaveSlotData slot,
            CheckpointNativeMaterializationReadReceipt materialized)
        {
            string folder;
            try { folder = PlatformSpecific.GetSaveFolder(); }
            catch (Exception) { folder = null; }

            if (CheckpointNativeMaterializationPatches.TryBindReleasedNewGameSlot(slot, folder,
                    materialized))
            {
                CoopMod.Logger.LogInfo(
                    "[NativeBootstrap] Linked the new game's save slot '" + slot.filename_no_extension +
                    "' to its campaign; saves with every player use the campaign from the start.");
                return;
            }

            CoopMod.Logger.LogWarning(
                "[NativeBootstrap] The new game's save slot could not be linked to its campaign; " +
                "saves with other players are refused until the game is loaded from its save.");
        }
    }
}
