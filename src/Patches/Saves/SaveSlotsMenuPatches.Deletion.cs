using HarmonyLib;
using System;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.UI;

namespace GraveyardKeeperCoop.Patches
{
    public partial class SaveSlotsMenuPatches
    {
        /// <summary>
        /// What the delete button saw when it allowed a delete: the slot the
        /// game's confirmation will delete and the game state around it. Kept
        /// until the next allowed press, and asked again by every native delete
        /// of that exact slot object, so a repeated Yes is checked again.
        /// </summary>
        private sealed class MenuDeleteTicket
        {
            internal readonly SaveSlotsMenuGUI Menu;
            internal readonly SaveSlotData Slot;
            internal readonly string Filename;
            internal readonly MainGame Game;
            internal readonly GameSave Save;
            internal readonly SaveSlotData LoadedSlot;
            internal readonly bool GameStarted;

            internal MenuDeleteTicket(SaveSlotsMenuGUI menu, SaveSlotData slot)
            {
                Menu = menu;
                Slot = slot;
                Filename = slot.filename_no_extension;
                Game = MainGame.me;
                Save = Game?.save;
                LoadedSlot = Game?.save_slot;
                GameStarted = MainGame.game_started;
            }

            // The same menu is still open on the same game, save and loaded slot
            // as when the press was allowed. A load that has begun since changes
            // the save or the started state before it changes what the policy
            // can see, so it ends the ticket.
            internal bool StillHolds(SaveSlotData slot)
            {
                MainGame game = MainGame.me;
                return Menu != null && Menu.is_shown &&
                    ReferenceEquals(Slot, slot) &&
                    string.Equals(Filename, slot.filename_no_extension, StringComparison.Ordinal) &&
                    ReferenceEquals(Game, game) &&
                    ReferenceEquals(Save, game?.save) &&
                    ReferenceEquals(LoadedSlot, game?.save_slot) &&
                    GameStarted == MainGame.game_started;
            }
        }

        private static MenuDeleteTicket pendingMenuDelete;

        private static SaveSlotDeletionDecision DecideMenuDelete(string filename) =>
            SaveSlotDeletionPolicy.Decide(filename,
                LobbyGUI.IsSaveSlotHeldByHostStart(filename),
                GraveyardKeeperCoop.Multiplayer.CampaignNewcomerHostEnrollment.IsActive,
                MainGame.game_started,
                MainGame.me?.save_slot?.filename_no_extension);

        private static void ReportMenuDeleteRefusal(string filename,
            SaveSlotDeletionDecision decision, string stage)
        {
            CoopMod.Logger.LogWarning(
                $"[SaveSlotsMenuPatch] Refused deletion of '{filename}' in the save menu at {stage}: {decision}");
            GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                SaveSlotDeletionPolicy.RefusalMessage(decision));
        }

        private static void ReportMenuDeleteFailure(string filename, string stage, Exception ex)
        {
            CoopMod.Logger.LogError(
                $"[SaveSlotsMenuPatch] Could not decide whether '{filename}' may be deleted at {stage}; it was not deleted: {ex}");
            try
            {
                GraveyardKeeperCoop.Utils.ChatManager.AddMessage(
                    SaveSlotDeletionPolicy.RefusalMessage(SaveSlotDeletionDecision.Invalid));
            }
            catch (Exception chatEx)
            {
                CoopMod.Logger.LogError(
                    $"[SaveSlotsMenuPatch] Could not tell the host the delete was refused: {chatEx.Message}");
            }
        }

        /// <summary>
        /// The delete button of the vanilla save list, reached from the in-game
        /// menu and from the main menu's load screen. A co-op save that the
        /// running game, a host start or a newcomer enrollment is using is
        /// refused with the lobby's chat line before the game opens its
        /// confirmation; every other save, co-op or not, is left to the game.
        /// The lobby asks the same policy (SaveSelectorPanel), and what a delete
        /// removes is still the game's own.
        /// The decision is asked twice, as the policy's contract says. This is
        /// the first ask, when the button is pressed. The confirmation is a
        /// plain yes/no dialog (DialogGUI) whose Yes runs the game's delete at
        /// once, and nothing in it prevents a load from starting while it is
        /// open (a click that reaches another row of the list, or the mod's
        /// own load flows). The loaded slot changes only through a load, and a
        /// load can begin between the press and the Yes. So an allowed press
        /// leaves a ticket, and the second ask is made by the
        /// PlatformSpecific.DeleteSlot prefix below, right before the native
        /// delete.
        /// </summary>
        [HarmonyPatch("OnDeleteSlotPressed")]
        [HarmonyPrefix]
        public static bool OnDeleteSlotPressed_Prefix(SaveSlotsMenuGUI __instance, SaveSlotData slot)
        {
            if (slot == null)
                return true;

            string filename = slot.filename_no_extension;
            try
            {
                if (!MainMenuPatches.IsMultiplayerSave(slot))
                    return true;

                SaveSlotDeletionDecision decision = DecideMenuDelete(filename);
                if (decision == SaveSlotDeletionDecision.Allowed)
                {
                    pendingMenuDelete = new MenuDeleteTicket(__instance, slot);
                    return true;
                }

                // The ticket of an earlier allowed press is left alone: its
                // confirmation may still be open, and it asks again at its Yes.
                ReportMenuDeleteRefusal(filename, decision, "press");
                return false;
            }
            catch (Exception ex)
            {
                // What the save is, or what uses it, could not be read: nothing
                // is deleted. The game's confirmation is not opened either.
                ReportMenuDeleteFailure(filename, "press", ex);
                return false;
            }
        }

        /// <summary>
        /// The native delete, for every save slot object (decision 23). A slot that
        /// holds an allowed menu ticket is asked as before. Any other co-op save is
        /// asked the in-use question: a slot that a host start, a newcomer enrollment
        /// or the running game uses is refused with the lobby's line and nothing is
        /// deleted. Every other save, a co-op save nothing uses, and a slot with no
        /// usable name, is left to the game, as in the menu. A policy read that throws
        /// refuses. A null slot runs as before.
        /// </summary>
        internal static bool AuthorizeNativeDelete(SaveSlotData slot)
        {
            if (slot == null)
                return true;
            MenuDeleteTicket ticket = pendingMenuDelete;
            if (ticket != null && ReferenceEquals(ticket.Slot, slot))
                return AuthorizeMenuDelete(slot);

            string filename = slot.filename_no_extension;
            try
            {
                // A save that is not a co-op save is the game's, as in the menu.
                if (!MainMenuPatches.IsMultiplayerSave(slot))
                    return true;

                SaveSlotDeletionDecision decision = DecideMenuDelete(filename);
                if (decision == SaveSlotDeletionDecision.Allowed ||
                    decision == SaveSlotDeletionDecision.Invalid)
                    return true;

                ReportMenuDeleteRefusal(filename, decision, "native");
                return false;
            }
            catch (Exception ex)
            {
                ReportMenuDeleteFailure(filename, "native", ex);
                return false;
            }
        }

        /// <summary>
        /// After the native delete: a typed co-op save (<c>coop_</c> and 32 hex digits)
        /// has a small index entry in the native save folder that the game's delete does
        /// not touch. Left there it counts toward the bound of 64 saves, so it is retired
        /// with the files (user decision 2026-11-23); the campaign's history and the
        /// characters of absent players are kept. Nothing runs unless the native delete
        /// itself ran: a refusal by the in-use policy (or by any other prefix) leaves the
        /// save and its entry alone, and the store removes nothing while the slot's data
        /// or info file still exists, so a save written again is not touched. A retire
        /// that fails must not fail the delete, which is already done: the failure is
        /// logged and the save list ignores an entry whose files are gone.
        /// </summary>
        internal static void RetireIndexEntryAfterNativeDelete(SaveSlotData slot,
            bool nativeDeleteRan)
        {
            if (!nativeDeleteRan || slot == null)
                return;
            string filename = null;
            try
            {
                filename = slot.filename_no_extension;
                if (!CheckpointNativeMaterializationStore.MustUseMaterializationIndex(filename))
                    return;
                if (CheckpointNativeMaterializationStore.TryRetireDeletedSlot(
                        PlatformSpecific.GetSaveFolder(), filename,
                        out bool removed, out CheckpointNativeMaterializationFailure failure))
                {
                    if (removed)
                        CoopMod.Logger.LogInfo(
                            $"[SaveSlotsMenuPatch] Retired the index entry of the deleted save '{filename}'");
                }
                else
                {
                    CoopMod.Logger.LogWarning(
                        $"[SaveSlotsMenuPatch] The index entry of the deleted save '{filename}' was not retired ({failure}); the save list ignores it");
                }
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning(
                    $"[SaveSlotsMenuPatch] The index entry of the deleted save '{filename}' was not retired: {ex.Message}");
            }
        }

        /// <summary>
        /// The second ask for the slot object that an allowed press holds a ticket
        /// for, reached through AuthorizeNativeDelete. True lets the native delete
        /// run only while the ticket still holds and the policy, read live, still
        /// allows it. Otherwise the host is told with the lobby's line and nothing
        /// is deleted; the game's completion callback does not run, so its row
        /// stays.
        /// </summary>
        internal static bool AuthorizeMenuDelete(SaveSlotData slot)
        {
            MenuDeleteTicket ticket = pendingMenuDelete;
            if (slot == null || ticket == null || !ReferenceEquals(ticket.Slot, slot))
                return true;

            string filename = ticket.Filename;
            try
            {
                SaveSlotDeletionDecision decision = DecideMenuDelete(slot.filename_no_extension);
                // The game moved on in a way the policy cannot name (a load has
                // begun, the menu closed, the objects were replaced): what the
                // save is now cannot be told, so it is not deleted.
                if (decision == SaveSlotDeletionDecision.Allowed && !ticket.StillHolds(slot))
                    decision = SaveSlotDeletionDecision.Invalid;
                if (decision == SaveSlotDeletionDecision.Allowed)
                    return true;

                ReportMenuDeleteRefusal(filename, decision, "answer");
                return false;
            }
            catch (Exception ex)
            {
                ReportMenuDeleteFailure(filename, "answer", ex);
                return false;
            }
        }
    }

    /// <summary>
    /// The game's native delete. Every call is asked the in-use question, and a
    /// slot with an allowed menu ticket is asked the ticket's question (decision 23).
    /// The postfix then retires the index entry of a typed save that the delete
    /// removed. It is the one place both delete routes pass through: the host's
    /// lobby panel and the game's own save list both end in this native method.
    /// </summary>
    [HarmonyPatch(typeof(PlatformSpecific), "DeleteSlot")]
    internal static class PlatformSpecificDeleteSlotPatch
    {
        [HarmonyPrefix]
        public static bool DeleteSlot_Prefix(SaveSlotData slot) =>
            SaveSlotsMenuPatches.AuthorizeNativeDelete(slot);

        [HarmonyPostfix]
        public static void DeleteSlot_Postfix(SaveSlotData slot, bool __runOriginal) =>
            SaveSlotsMenuPatches.RetireIndexEntryAfterNativeDelete(slot, __runOriginal);
    }
}
