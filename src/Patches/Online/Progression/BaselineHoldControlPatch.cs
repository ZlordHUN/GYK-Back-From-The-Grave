using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Tells the joiner's starting-world-data hold about every control write,
    /// so a scene that takes control during the hold keeps it when the hold
    /// ends (see GameLoadSync.ObserveCharacterControlWrite).
    /// </summary>
    [HarmonyPatch]
    internal static class BaselineHoldControlPatch
    {
        [HarmonyPatch(typeof(BaseCharacterComponent), nameof(BaseCharacterComponent.control_enabled), MethodType.Setter)]
        [HarmonyPrefix]
        private static void Prefix(BaseCharacterComponent __instance, bool value)
        {
            try
            {
                GameLoadSync.Instance?.ObserveCharacterControlWrite(__instance, value);
            }
            catch (System.Exception ex)
            {
                CoopMod.Logger.LogWarning("[GameLoadSync] Control write check failed: " + ex.Message);
            }
        }
    }
}
