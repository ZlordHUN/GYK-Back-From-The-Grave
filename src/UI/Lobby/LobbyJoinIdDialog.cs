using System;
using UnityEngine;

namespace GraveyardKeeperCoop.UI
{
    /// <summary>
    /// Native two-button dialog: explicit Paste when empty, then a separate Join
    /// confirmation. Clipboard contents are never read on open or logged.
    /// </summary>
    internal sealed class LobbyJoinIdDialog : MonoBehaviour
    {
        private static LobbyJoinIdDialog active;
        private const int MaxInputLength = 128;
        private DialogGUI dialog;
        private DialogButtonsGUI buttons;
        private Action<string> onConfirm;
        private string buffer = string.Empty;
        private bool finished;
        private bool inputEncoding;
        private string dialogTitle;

        internal static bool IsOpen => active != null && !active.finished;

        internal static void Show(Action<string> onConfirm)
        {
            DialogGUI dialog = GUIElements.me?.dialog;
            if (IsOpen || dialog == null || dialog.is_shown)
                return;

            active = dialog.gameObject.AddComponent<LobbyJoinIdDialog>();
            active.dialog = dialog;
            active.buttons = dialog.GetComponentInChildren<DialogButtonsGUI>(true);
            active.onConfirm = onConfirm;
            if (dialog.label_2 != null)
                active.inputEncoding = dialog.label_2.supportEncoding;
            if (active.buttons == null || dialog.label_2 == null)
            {
                active.Close();
                return;
            }
            dialog.Open("Join by Lobby Code", "Paste", active.OnPrimary,
                "Cancel", active.Close, null, GameKey.Select, GameKey.Back,
                " ", false,
                "Type the host's lobby code or numeric ID, or choose Paste. Ctrl+V replaces it.\n" +
                "Invisible hosts can share a code. Private lobbies still require a Steam invite.");
            active.dialogTitle = dialog.label_1?.text;
            dialog.label_2.supportEncoding = false;
            active.Refresh();
        }

        internal static void CloseActive()
        {
            active?.Close();
        }

        private void OnPrimary()
        {
            if (finished)
                return;
            if (dialog == null || !dialog.is_shown || dialog.label_1?.text != dialogTitle)
            {
                Close();
                return;
            }
            if (string.IsNullOrWhiteSpace(buffer))
            {
                Paste();
                return;
            }
            string submitted = buffer.Trim();
            Action<string> callback = onConfirm;
            Close();
            callback?.Invoke(submitted);
        }

        private void Paste()
        {
            try
            {
                string pasted = GUIUtility.systemCopyBuffer ?? string.Empty;
                // Reject oversized clipboard text as a whole, never truncate it
                // into what could accidentally become a different valid code or ID.
                buffer = pasted.Length <= MaxInputLength ? pasted.Trim() : string.Empty;
                Refresh();
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[LobbyJoinIdDialog] Clipboard unavailable: " + ex.GetType().Name);
            }
        }

        private void Update()
        {
            if (finished)
                return;
            if (dialog == null || !dialog.is_shown || dialog.label_1?.text != dialogTitle)
            {
                Close();
                return;
            }

            bool modifier = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl) ||
                            Input.GetKey(KeyCode.LeftCommand) || Input.GetKey(KeyCode.RightCommand);
            if (modifier && Input.GetKeyDown(KeyCode.V))
            {
                Paste();
                return;
            }
            if (modifier && Input.GetKeyDown(KeyCode.A))
            {
                buffer = string.Empty;
                Refresh();
                return;
            }
            if (modifier)
                return;

            string previous = buffer;
            foreach (char character in Input.inputString)
            {
                if (character == '\b' && buffer.Length > 0)
                    buffer = buffer.Substring(0, buffer.Length - 1);
                else if (character >= ' ' && character <= '~' && buffer.Length < MaxInputLength)
                    buffer += character;
            }
            if (buffer != previous)
                Refresh();
        }

        private void Refresh()
        {
            if (finished || dialog == null)
                return;
            dialog.label_2.text = string.IsNullOrEmpty(buffer) ? "Lobby Code: _" : buffer + "_";
            // Set two buttons directly so Paste keeps the dialog open. The native
            // three-button helper lacks a third controller key and is not used.
            buttons.Set(string.IsNullOrWhiteSpace(buffer) ? "Paste" : "Join", OnPrimary,
                "Cancel", Close, null, null, GameKey.Select, GameKey.Back);
        }

        private void Close()
        {
            Retire(hideDialog: true);
        }

        private void Retire(bool hideDialog)
        {
            if (finished)
                return;
            finished = true;
            if (dialog != null)
            {
                if (dialog.label_2 != null)
                    dialog.label_2.supportEncoding = inputEncoding;
                if (hideDialog && dialog.is_shown && dialogTitle != null && dialog.label_1?.text == dialogTitle)
                    dialog.Hide(true);
            }
            if (active == this)
                active = null;
            Destroy(this);
        }

        private void OnDisable()
        {
            // Native Hide disables this GameObject before setting is_shown=false.
            // Retire without another Hide call; Update will no longer run.
            Retire(hideDialog: false);
        }

        private void OnDestroy()
        {
            if (active == this)
                active = null;
        }
    }
}
