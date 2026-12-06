using System;
using FlowCanvas;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using NodeCanvas.Framework;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(Flow_CustomTeleportToDungeonLvl), "TeleportToLvl", new[] { typeof(Flow) })]
    internal static class DungeonScriptedEntryPatches
    {
        [HarmonyPrefix]
        internal static bool Prefix(Flow_CustomTeleportToDungeonLvl __instance, Flow flow) =>
            DungeonPickerTransition.RunCustom(__instance, flow);
    }

    [HarmonyPatch]
    internal static class DungeonScriptedEntryGraphPatches
    {
        [HarmonyPatch(typeof(Graph), "Stop", new[] { typeof(bool) })]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static void StopPrefix(Graph __instance) =>
            DungeonScriptedEntrySource.InvalidateGraph(__instance);

        [HarmonyPatch(typeof(Graph), "Pause", new Type[0])]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        internal static void PausePrefix(Graph __instance) =>
            DungeonScriptedEntrySource.InvalidateGraph(__instance);
    }
}
