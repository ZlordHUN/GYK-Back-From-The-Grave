using System;
using System.Reflection;
using DLCRefugees;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// The camp's quality callback on each machine (RefugeeCampCallbackPolicy). A member of an online session skips the native
    /// body, so its camp writes and paradise check never run; the host runs the body as native, then starts the paradise
    /// scene once on each rising edge of its condition. The latch is cleared whenever the camp starts, stops, initializes or
    /// is torn down.
    /// </summary>
    [HarmonyPatch]
    internal static class RefugeeCampCallbackPatches
    {
        private static readonly ParadiseStartLatch Paradise = new ParadiseStartLatch();
        private static PropertyInfo dataProperty;

        private static bool HoldsOnThisPeer()
        {
            var online = OnlineCoopManager.Instance;
            return RefugeeCampCallbackPolicy.HoldsNativeBody(online?.IsOnlineCoopEnabled == true, online?.IsHost == true);
        }

        /// <summary>
        /// The camp's living flag, read from the engine's private data property. The property only reads the save's camp
        /// data, so this does not run the item reconciliation.
        /// </summary>
        private static bool CampIsLiving(RefugeesCampEngine engine)
        {
            dataProperty ??= AccessTools.Property(typeof(RefugeesCampEngine), "Data");
            var data = dataProperty?.GetValue(engine) as RefugeeCampData;
            return data != null && data.is_camp_living;
        }

        [HarmonyPatch(typeof(RefugeesCampEngine), "WorldZoneComputed")]
        [HarmonyPrefix]
        internal static bool WorldZoneComputed_Prefix()
        {
            return !HoldsOnThisPeer();
        }

        [HarmonyPatch(typeof(RefugeesCampEngine), "WorldZoneComputed")]
        [HarmonyPostfix]
        internal static void WorldZoneComputed_Postfix(RefugeesCampEngine __instance, string world_zone_id, float world_zone_quality)
        {
            if (HoldsOnThisPeer())
                return;
            try
            {
                if (Paradise.Observe(world_zone_id, CampIsLiving(__instance), world_zone_quality))
                    CoopMod.Logger.LogInfo("[RefugeeCamp] Paradise quality reached on the host; the paradise scene starts once.");
            }
            catch (Exception ex)
            {
                Paradise.Reset();
                CoopMod.Logger.LogWarning("[RefugeeCamp] Paradise edge not read: " + ex.Message);
            }
        }

        [HarmonyPatch(typeof(RefugeesCampEngine), "Init")]
        [HarmonyPostfix]
        internal static void Init_Postfix()
        {
            Paradise.Reset();
        }

        [HarmonyPatch(typeof(RefugeesCampEngine), "DeInit")]
        [HarmonyPostfix]
        internal static void DeInit_Postfix()
        {
            Paradise.Reset();
        }

        [HarmonyPatch(typeof(RefugeesCampEngine), "StartCampLive")]
        [HarmonyPostfix]
        internal static void StartCampLive_Postfix()
        {
            Paradise.Reset();
        }

        [HarmonyPatch(typeof(RefugeesCampEngine), "StopCampLive")]
        [HarmonyPostfix]
        internal static void StopCampLive_Postfix()
        {
            Paradise.Reset();
        }
    }
}
