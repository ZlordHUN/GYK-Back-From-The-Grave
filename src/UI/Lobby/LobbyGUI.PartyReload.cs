using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;
using UnityEngine;

namespace GraveyardKeeperCoop.UI
{
    // The lobby screen's part in the host's in-game Load for the whole party
    // (PartyReload): the host's lobby reopens over the Steam lobby it kept,
    // picks the chosen save and readies up; a member's lobby readies up. While
    // the reload runs the screen stays hidden under the loading screen.
    public partial class LobbyGUI
    {
        // Set while the host's lobby screen reopens over the lobby it kept
        // through a reload: InitializeAsHost then creates no new Steam lobby.
        private static bool openOverExistingLobby;
        private bool partyReloadVeiled;
        private bool partyReloadListRefreshed;

        /// <summary>
        /// Opens the host's lobby screen over the current Steam lobby, without
        /// creating a new one. False when the screen did not open.
        /// </summary>
        internal static bool OpenForPartyReload()
        {
            LobbyGUI gui = Instance ?? Create();
            if (gui == null)
                return false;
            gui.partyReloadListRefreshed = false;
            openOverExistingLobby = true;
            try { gui.Open(); }
            finally { openOverExistingLobby = false; }
            return gui.is_shown;
        }

        /// <summary>
        /// Selects the save the host chose for the reload, through the same
        /// receipt check the lobby uses for a managed campaign save. The list
        /// is read again once when the save is not on it yet.
        /// </summary>
        internal bool TrySelectPartyReloadSlot(string basename)
        {
            if (saveSelectorPanel == null || string.IsNullOrEmpty(basename))
                return false;
            SaveSlotData current = saveSelectorPanel.GetSelectedSlot();
            if (current != null && current.filename_no_extension == basename)
                return true;
            if (saveSelectorPanel.TrySelectCurrentManagedSlotByFilename(basename, out _))
                return true;
            if (partyReloadListRefreshed)
                return false;
            partyReloadListRefreshed = true;
            CoopMod.Logger.LogInfo("[PartyReload] '" + basename + "' is not in the lobby's save list; reading it again");
            saveSelectorPanel.RefreshSaveSlots();
            return saveSelectorPanel.TrySelectCurrentManagedSlotByFilename(basename, out _);
        }

        /// <summary>Marks this player Ready, as the Ready button does.</summary>
        internal void SetPartyReloadReady()
        {
            if (!LobbyReadySystem.IsLocalPlayerReady())
                LobbyReadySystem.SetLocalReady(true);
            isLocalReady = LobbyReadySystem.IsLocalPlayerReady();
            UpdateStartButtonText();
        }

        /// <summary>Starts the selected save, as the host's Start does.</summary>
        internal void StartPartyReload() => RunHostStartWithReceiptScope();

        // The lobby screen draws under or over the loading screen depending on
        // the game's panel depths, so during a reload it is made transparent
        // instead, and every open and hide puts it back.
        private void ApplyPartyReloadVeil(bool veiled)
        {
            if (veiled == partyReloadVeiled)
                return;
            partyReloadVeiled = veiled;
            UIPanel panel = GetComponent<UIPanel>();
            if (panel != null)
                panel.alpha = veiled ? 0f : 1f;
            CoopMod.Logger.LogInfo(veiled
                ? "[PartyReload] Lobby screen hidden under the loading screen"
                : "[PartyReload] Lobby screen shown");
        }
    }
}
