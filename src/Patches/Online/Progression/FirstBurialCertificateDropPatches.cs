using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class FirstBurialCertificateDropPatches
    {
        [HarmonyPatch(typeof(DropResGameObject), "DoTryMerging")]
        [HarmonyPrefix]
        internal static bool Merge_Prefix(DropResGameObject __instance) => FirstBurialCertificateDrop.MayMerge(__instance);

        [HarmonyPatch(typeof(WorldGameObject), "CanCollectDrop")]
        [HarmonyPrefix]
        internal static bool CanCollectDrop_Prefix(WorldGameObject __instance, DropResGameObject __0, ref int __result)
        {
            if (FirstBurialCertificateDrop.CanCollect(__0?.res, __instance)) return true;
            __result = 0;
            return false;
        }

        [HarmonyPatch(typeof(DropResGameObject), "CanPickupWithInteraction")]
        [HarmonyPrefix]
        internal static bool CanPickup_Prefix(DropResGameObject __instance, BaseCharacterComponent __0, ref bool __result)
        {
            if (FirstBurialCertificateDrop.CanCollect(__instance?.res, __0?.wgo)) return true;
            __result = false;
            return false;
        }

        [HarmonyPatch(typeof(DropResGameObject), "CollectDrop")]
        [HarmonyPrefix]
        internal static bool Collect_Prefix(DropResGameObject __instance, WorldGameObject player,
            out FirstBurialCertificateDrop.Collection __state) =>
            FirstBurialCertificateDrop.BeginCollection(__instance, player, out __state);

        [HarmonyPatch(typeof(DropResGameObject), "CollectDrop")]
        [HarmonyPostfix]
        [HarmonyPriority(Priority.High)]
        internal static void Collect_Postfix(FirstBurialCertificateDrop.Collection __state) =>
            FirstBurialCertificateDrop.EndCollection(__state);

        [HarmonyPatch(typeof(DropResGameObject), "CollectDrop")]
        [HarmonyFinalizer]
        internal static Exception Collect_Finalizer(Exception __exception, FirstBurialCertificateDrop.Collection __state)
        {
            FirstBurialCertificateDrop.EndCollection(__state, __exception);
            return __exception;
        }
    }
}
