using System;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class PlayerDeathTransition
    {
        [ThreadStatic] private static DialogCallState dialogCall;

        internal sealed class DialogCallState : IDisposable
        {
            internal readonly object Owner;
            private readonly DialogCallState previous;
            private bool disposed;
            internal DialogCallState(object owner, DialogCallState previous)
            {
                Owner = owner; this.previous = previous;
            }
            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                if (ReferenceEquals(dialogCall, this)) dialogCall = previous;
            }
        }

        internal static DialogCallState EnterDialogOpen(DialogGUI dialog)
        {
            Entry entry = active, owner = null;
            if (entry != null && ReferenceEquals(entry.dialog, dialog))
            {
                if (entry.dialogPermit)
                {
                    entry.dialogPermit = false;
                    entry.RequireCurrent();
                    owner = entry;
                }
                else { entry.ownershipLost = true; entry.dialogForeign = true; }
            }
            // A retired death waiting to be finished must not close a dialog that is no longer its own.
            Entry waiting = interrupted;
            if (waiting != null && ReferenceEquals(waiting.dialog, dialog)) waiting.dialogForeign = true;
            var state = new DialogCallState(owner, dialogCall);
            dialogCall = state;
            return state;
        }

        internal static void BindDialogButtons(DialogButtonsGUI buttons,
            ref GJCommons.VoidDelegate delegate1, ref GJCommons.VoidDelegate delegate2, ref GJCommons.VoidDelegate delegate3)
        {
            Entry entry = dialogCall?.Owner as Entry;
            if (entry == null)
            {
                // A newer/unrelated native dialog keeps its own registration.
                if (active != null && ReferenceEquals(active.buttons, buttons)) { active.ownershipLost = true; active.dialogForeign = true; }
                Entry waiting = interrupted;
                if (waiting != null && ReferenceEquals(waiting.buttons, buttons)) waiting.dialogForeign = true;
                return;
            }
            if (!ReferenceEquals(entry.buttons, buttons)) throw new Expired();
            if (!entry.buttonsPermit)
            {
                // A direct newer Set during our authorization is not our
                // registration. Let it install; the old caller's post-query
                // ownership check stops before its native Set can overwrite it.
                entry.ownershipLost = true; entry.dialogForeign = true;
                return;
            }
            entry.buttonsPermit = false;
            entry.RequireCurrent();
            entry.buttonsBound = true;
            delegate1 = entry.WrapButton(delegate1);
            delegate2 = entry.WrapButton(delegate2);
            delegate3 = entry.WrapButton(delegate3);
        }

        private sealed partial class Entry
        {
            internal bool dialogPermit, buttonsPermit, buttonsBound;
            private bool buttonUsed, buttonActive, dialogClosed;
            // The first native option this death registered: the native close of its own dialog, kept so the finish of an
            // interrupted death can close it without a click.
            private GJCommons.VoidDelegate closeNative;

            private void ShowDialog(string text)
            {
                RequireCurrent();
                phase = Phase.Dialog;
                dialogPermit = buttonsPermit = true;
                try
                {
                    dialog.OpenOK(text, () =>
                    {
                        // Only our guarded native button may reach on_hide.
                        // A retained raw closure cannot bypass the pre-Hide check.
                        if (!buttonActive || dialogClosed) return;
                        dialogClosed = true;
                        RunStep(() =>
                        {
                            if (phase != Phase.DialogClosing || dialog.is_shown) throw new Expired();
                            BeginFade();
                        });
                    }, "", false, "");
                    if (!finished)
                    {
                        RequireCurrent();
                        if (dialogPermit || buttonsPermit || !buttonsBound) throw new Expired();
                    }
                }
                finally { dialogPermit = buttonsPermit = false; }
            }

            internal GJCommons.VoidDelegate WrapButton(GJCommons.VoidDelegate native)
            {
                if (native == null) return null;
                if (closeNative == null) closeNative = native;
                return () =>
                {
                    if (buttonUsed) return;
                    // A retired entry has no sequence left to run, but its dialog must still be closable.
                    if (finished) { CloseDialogNatively(native); return; }
                    RunStep(() =>
                    {
                        if (phase != Phase.Dialog || !dialog.is_shown) throw new Expired();
                        // Shared consumption for every option; guard BEFORE
                        // native Hide(true), which itself can invoke callbacks.
                        buttonUsed = true;
                        phase = Phase.DialogClosing;
                        buttonActive = true;
                        try { native(); }
                        finally { buttonActive = false; }
                    });
                };
            }

            // Closes this death's own dialog through its native close, starting nothing of the sequence. It only acts
            // on a dialog that is still shown with this death's own registration: a newer dialog or button registration
            // (dialogForeign), a hidden dialog or a replaced GUI is left alone.
            private void CloseDialogNatively(GJCommons.VoidDelegate close)
            {
                if (close == null || buttonUsed || dialogClosed || dialogForeign || !buttonsBound) return;
                if (dialog == null || !dialog.is_shown || gui == null || !ReferenceEquals(GUIElements.me, gui) ||
                    !ReferenceEquals(gui.dialog, dialog)) return;
                // Consume the registration first, so the native on_hide continuation runs nothing of the old sequence
                // and no second click or finish closes it again.
                buttonUsed = dialogClosed = true;
                close();
            }
        }
    }
}
