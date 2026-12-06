using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// A member who is online with sync enabled buys through the host command
    /// route: the host decides, and the buyer debits on the accepting answer.
    /// The host and offline play run the native purchase.
    /// </summary>
    [HarmonyPatch]
    internal static class TechPurchasePatches
    {
        [HarmonyPatch(typeof(GameSave), "BuyTech")]
        [HarmonyPrefix]
        internal static bool BuyTech_Prefix(GameSave __instance, string tech_id, ref bool __result)
        {
            var sync = TechSync.Instance;
            if (sync == null || !sync.RoutesMemberPurchases)
                return true;

            __result = TechPurchaseRoute.TryBuy(__instance, tech_id);
            return false;
        }
    }
}
