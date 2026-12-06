using System.Collections.Generic;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(DialogButtonsGUI), "SetEnabled")]
    internal static class DialogButtonBindingPatches
    {
        // Native Set always registers Select AND Back, even for a single OK
        // button. Do not consume Back or route it to an unrelated confirmation.
        [HarmonyPrefix]
        internal static void Prefix(List<GJCommons.VoidDelegate> ____delegates,
            ref bool enable_1, ref bool enable_2, ref bool enable_3)
        {
            // Labels are not binding authority: native ItemCountGUI/DialogGUI
            // intentionally provide an unlabeled keyboard Back callback.
            int count = ____delegates?.Count ?? 0;
            enable_1 &= count > 0 && ____delegates[0] != null;
            enable_2 &= count > 1 && ____delegates[1] != null;
            enable_3 &= count > 2 && ____delegates[2] != null;
        }
    }
}
