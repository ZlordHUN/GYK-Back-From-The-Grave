using HarmonyLib;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    public partial class OnlineDialoguePatches
    {
        // The game often opens the next answer menu from inside the previous menu's choice callback, then lets the
        // old menu fade out. When the old menu is destroyed, the game clears MultiAnswerGUI._current, which by then
        // names the new, still open menu. Solo play does not read _current again. Co-op does: the chooser's choice
        // broadcast and an observer's close of its read-only copy both look up the live menu through it, so the
        // choice on the follow-up menu was never sent and the other players' copy stayed open.
        // In co-op, a destroyed menu that is no longer the current one leaves the pointer on the live menu.
        [HarmonyPatch(typeof(MultiAnswerGUI), nameof(MultiAnswerGUI.DestroyBubble))]
        [HarmonyPrefix]
        internal static void MultiAnswerGUI_DestroyBubble_KeepLiveMenuPrefix(
            MultiAnswerGUI __instance,
            out MultiAnswerGUI __state)
        {
            __state = null;
            OnlineCoopManager online = OnlineCoopManager.Instance;
            if (online == null || !online.IsOnlineCoopEnabled)
                return;

            MultiAnswerGUI current = GetCurrentMultiAnswer();
            if (current != null && !ReferenceEquals(current, __instance))
                __state = current;
        }

        [HarmonyPatch(typeof(MultiAnswerGUI), nameof(MultiAnswerGUI.DestroyBubble))]
        [HarmonyPostfix]
        internal static void MultiAnswerGUI_DestroyBubble_KeepLiveMenuPostfix(
            MultiAnswerGUI __instance,
            MultiAnswerGUI __state)
        {
            // Unity's null check: a menu destroyed in the meantime is not put back.
            if (__state == null || ReferenceEquals(__state, __instance) ||
                GetCurrentMultiAnswer() != null || !__state.gameObject.activeInHierarchy ||
                CurrentAnswerGuiField == null)
                return;

            CurrentAnswerGuiField.SetValue(null, __state);
            CoopMod.Logger.LogInfo(
                "[OnlineDialogue] Kept the open answer menu current after the previous menu closed");
        }
    }
}
