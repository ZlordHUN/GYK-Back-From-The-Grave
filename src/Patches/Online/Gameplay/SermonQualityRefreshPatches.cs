using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class SermonQualityRefreshPatches
    {
        [HarmonyPatch(typeof(PrayCraftGUI), nameof(PrayCraftGUI.Open))]
        [HarmonyPrefix]
        internal static bool Open_Prefix(PrayCraftGUI __instance, WorldGameObject craftery_wgo,
            out SermonQualityRefresh.OpenScope __state) =>
            SermonQualityRefresh.BeginOpen(__instance, craftery_wgo, out __state);

        [HarmonyPatch(typeof(PrayCraftGUI), nameof(PrayCraftGUI.Open))]
        [HarmonyPostfix]
        internal static void Open_Postfix(SermonQualityRefresh.OpenScope __state, bool __runOriginal) =>
            SermonQualityRefresh.CompleteOpen(__state, __runOriginal);

        [HarmonyPatch(typeof(PrayCraftGUI), nameof(PrayCraftGUI.Open))]
        [HarmonyFinalizer]
        internal static Exception Open_Finalizer(SermonQualityRefresh.OpenScope __state, Exception __exception)
        {
            SermonQualityRefresh.EndOpen(__state, __exception);
            return __exception;
        }

        [HarmonyPatch(typeof(PrayCraftGUI), nameof(PrayCraftGUI.OnPrayButtonPressed))]
        [HarmonyPrefix]
        internal static bool Start_Prefix(PrayCraftGUI __instance, out SermonQualityRefresh.StartScope __state) =>
            SermonQualityRefresh.BeforeStart(__instance, out __state);

        [HarmonyPatch(typeof(PrayCraftGUI), nameof(PrayCraftGUI.OnPrayButtonPressed))]
        [HarmonyFinalizer]
        internal static Exception Start_Finalizer(SermonQualityRefresh.StartScope __state, Exception __exception)
        {
            SermonQualityRefresh.EndStart(__state, __exception);
            return __exception;
        }

        [HarmonyPatch(typeof(BaseGUI), nameof(BaseGUI.Hide))]
        [HarmonyPrefix]
        internal static void Hide_Prefix(BaseGUI __instance) => SermonQualityRefresh.MenuHiding(__instance);
    }
}
