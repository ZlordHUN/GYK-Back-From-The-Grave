using System;
using System.Threading;

namespace GraveyardKeeperCoop.UI
{
    internal sealed class SaveSlotDeletionConfirmationCallbacks
    {
        internal readonly Action Yes;
        internal readonly Action No;
        internal readonly Action Hide;

        internal SaveSlotDeletionConfirmationCallbacks(Action yes, Action no, Action hide)
        {
            Yes = yes;
            No = no;
            Hide = hide;
        }
    }

    /// <summary>
    /// The identities and values that made one delete confirmation safe to open.
    /// A Yes callback only runs while this exact target, game, and UI lifetime are
    /// still current.
    /// </summary>
    internal sealed class SaveSlotDeletionConfirmationContext
    {
        internal readonly object Panel;
        internal readonly object PanelLifetime;
        internal readonly object PanelRoot;
        internal readonly object TargetSlot;
        internal readonly object TargetSave;
        internal readonly string TargetFilename;
        internal readonly object SelectedSlot;
        internal readonly bool HasSelection;
        internal readonly object Lobby;
        internal readonly object Ui;
        internal readonly object Dialog;
        internal readonly object SaveMenu;
        internal readonly object Game;
        internal readonly object WorldRoot;
        internal readonly object GameSave;
        internal readonly object GameSaveSlot;
        internal readonly bool GameStarted;

        internal SaveSlotDeletionConfirmationContext(object panel, object panelLifetime,
            object panelRoot, object targetSlot, object targetSave, string targetFilename,
            object selectedSlot, bool hasSelection, object lobby, object ui, object dialog,
            object saveMenu, object game, object worldRoot, object gameSave,
            object gameSaveSlot, bool gameStarted)
        {
            Panel = panel;
            PanelLifetime = panelLifetime;
            PanelRoot = panelRoot;
            TargetSlot = targetSlot;
            TargetSave = targetSave;
            TargetFilename = targetFilename;
            SelectedSlot = selectedSlot;
            HasSelection = hasSelection;
            Lobby = lobby;
            Ui = ui;
            Dialog = dialog;
            SaveMenu = saveMenu;
            Game = game;
            WorldRoot = worldRoot;
            GameSave = gameSave;
            GameSaveSlot = gameSaveSlot;
            GameStarted = gameStarted;
        }

        internal bool CanConfirm => Panel != null && PanelLifetime != null &&
            TargetSlot != null && !string.IsNullOrEmpty(TargetFilename);

        internal bool Matches(SaveSlotDeletionConfirmationContext current)
        {
            return current != null && CanConfirm && current.CanConfirm &&
                ReferenceEquals(Panel, current.Panel) &&
                ReferenceEquals(PanelLifetime, current.PanelLifetime) &&
                ReferenceEquals(PanelRoot, current.PanelRoot) &&
                ReferenceEquals(TargetSlot, current.TargetSlot) &&
                ReferenceEquals(TargetSave, current.TargetSave) &&
                string.Equals(TargetFilename, current.TargetFilename,
                    StringComparison.Ordinal) &&
                ReferenceEquals(SelectedSlot, current.SelectedSlot) &&
                HasSelection == current.HasSelection &&
                ReferenceEquals(Lobby, current.Lobby) &&
                ReferenceEquals(Ui, current.Ui) &&
                ReferenceEquals(Dialog, current.Dialog) &&
                ReferenceEquals(SaveMenu, current.SaveMenu) &&
                ReferenceEquals(Game, current.Game) &&
                ReferenceEquals(WorldRoot, current.WorldRoot) &&
                ReferenceEquals(GameSave, current.GameSave) &&
                ReferenceEquals(GameSaveSlot, current.GameSaveSlot) &&
                GameStarted == current.GameStarted;
        }
    }

    /// <summary>
    /// Owns one Yes/No dialog lifetime. A stale or replayed Yes callback cannot
    /// invoke its delete action.
    /// </summary>
    internal sealed class SaveSlotDeletionConfirmation
    {
        private readonly SaveSlotDeletionConfirmationContext captured;
        private int completed;

        internal SaveSlotDeletionConfirmation(SaveSlotDeletionConfirmationContext context)
        {
            captured = context;
        }

        internal bool TryConfirm(SaveSlotDeletionConfirmationContext current,
            Action delete)
        {
            if (Interlocked.Exchange(ref completed, 1) != 0 ||
                captured == null || !captured.Matches(current) || delete == null)
                return false;

            delete();
            return true;
        }

        /// <summary>
        /// Builds the exact callbacks passed to DialogGUI.OpenYesNo. Its native hide
        /// callback runs before either answer, so Hide only clears visibility; No
        /// separately invalidates the ticket, while Yes consumes it in TryConfirm.
        /// </summary>
        internal SaveSlotDeletionConfirmationCallbacks CreateDialogCallbacks(
            Func<SaveSlotDeletionConfirmationContext> current, Action delete,
            Action clearVisibleFlag, Action stale)
        {
            return new SaveSlotDeletionConfirmationCallbacks(
                () =>
                {
                    clearVisibleFlag?.Invoke();
                    SaveSlotDeletionConfirmationContext snapshot = current == null
                        ? null : current();
                    if (!TryConfirm(snapshot, delete)) stale?.Invoke();
                },
                () =>
                {
                    Invalidate();
                    clearVisibleFlag?.Invoke();
                },
                () => clearVisibleFlag?.Invoke());
        }

        internal void Invalidate() => Interlocked.Exchange(ref completed, 1);
    }
}
