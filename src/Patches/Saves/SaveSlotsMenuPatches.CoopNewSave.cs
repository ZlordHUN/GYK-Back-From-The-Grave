using System;
using System.Threading;
using GraveyardKeeperCoop.Features;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.UI;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    // Kept apart from SaveSlotsMenuPatches.LoadAdmission.cs so the
    // source-linked harnesses that compile that file need none of the members
    // used here; without this part New Save keeps its name prompt.
    public partial class SaveSlotsMenuPatches
    {
        /// <summary>
        /// In a co-op session, New Save saves the running campaign over its own
        /// managed save (user decision 2026-12-03). Saving that slot is the
        /// campaign's checkpoint save: the host saves every admitted player's
        /// character with the world, and a member's save asks the host for
        /// one. A separate save made there would hold only the world, and an
        /// online load refuses it. Outside a co-op session, or when the running
        /// game is not a managed campaign, New Save keeps its name prompt.
        /// </summary>
        static partial void FindCoopCampaignSlotForNewSave(ref SaveSlotData slot)
        {
            if (SteamLobbyManager.Instance?.IsInLobby != true ||
                OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true)
                return;
            SaveSlotData session = MainGame.me?.save_slot;
            string name = session?.filename_no_extension;
            if (string.IsNullOrEmpty(name) ||
                !CheckpointNativeMaterializationStore.MustUseMaterializationIndex(name))
                return;
            slot = session;
        }

        /// <summary>
        /// The host types a name, as for any New Save, and the running game is
        /// saved as a separate new save under that name, with every player's
        /// character (user decision 2026-12-04: separate saves; every other
        /// save is kept, and the running game's own save is not written). A
        /// member's save is made by the host as a save of the running game, so
        /// a member saves at once without a prompt.
        /// </summary>
        static partial void SaveCoopCampaignFromNewSave(SaveSlotsMenuGUI menu,
            SaveSlotData campaignSlot)
        {
            if (menu == null || campaignSlot == null)
                return;
            if (SteamLobbyManager.Instance?.IsHost != true)
            {
                SaveOverExistingSlot(menu, campaignSlot);
                return;
            }
            if (!ManualSaveNewSaveFlow.TryCaptureMenuGeneration(menu, out object generation))
            {
                CoopMod.Logger.LogWarning(
                    "[SaveSlotsMenuPatch] New Save: the save menu changed before the name prompt; nothing was saved");
                return;
            }

            string file = campaignSlot.filename_no_extension;
            string defaultName = DateTime.Now.ToString("HH:mm, dd MMM yyyy");
            int resolved = 0;
            RenameSaveDialog.Show(defaultName,
                onConfirm: customName =>
                {
                    if (Interlocked.Exchange(ref resolved, 1) != 0)
                        return;
                    SaveSlotData current = null;
                    FindCoopCampaignSlotForNewSave(ref current);
                    if (!ManualSaveNewSaveFlow.IsCurrentMenuGeneration(menu, generation) ||
                        !MainMenuPatches.IsSaveGameMode ||
                        !ReferenceEquals(current, campaignSlot))
                    {
                        CoopMod.Logger.LogWarning(
                            "[SaveSlotsMenuPatch] Ignored a stale save name: the save menu or the session changed while it was typed");
                        return;
                    }
                    string name = string.IsNullOrWhiteSpace(customName)
                        ? defaultName : customName.Trim();
                    CoopMod.Logger.LogInfo(
                        "[SaveSlotsMenuPatch] Saving the running co-op game as the new save \"" + name +
                        "\" (running save " + file + ")");
                    // Only the save call made inside the scope becomes the new save.
                    using (CampaignSaveManifestPatches.BeginNewCampaignSave(file, name))
                        SaveOverExistingSlot(menu, campaignSlot);
                },
                onCancel: () => Interlocked.Exchange(ref resolved, 1));
        }

        // The save menu's own save over a row: never an automatic save (see CoopSaveKinds).
        static partial void BeginMenuSaveScope(SaveSlotData slot, ref IDisposable scope)
        {
            string file = slot?.filename_no_extension;
            if (!string.IsNullOrEmpty(file))
                scope = CampaignSaveManifestPatches.BeginMenuSave(file);
        }

        /// <summary>
        /// The host of a running online party picked <paramref name="slot"/>
        /// in the in-game Load menu: it is loaded for everyone (PartyReload),
        /// after the host confirms.
        /// </summary>
        static partial void TryRouteInGamePartyLoad(SaveSlotsMenuGUI menu,
            SaveSlotData slot, ref bool handled)
        {
            handled = PartyReload.TryBeginHost(menu, slot);
        }
    }
}
