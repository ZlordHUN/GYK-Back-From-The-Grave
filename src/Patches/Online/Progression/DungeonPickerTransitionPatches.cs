using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class DungeonPickerTransitionPatches
    {
        [HarmonyPatch(typeof(DungeonLevelGUIItem), "OnEnterToDungeon")]
        [HarmonyPrefix]
        internal static bool EnterPrefix(DungeonLevelGUIItem __instance) =>
            DungeonPickerTransition.Run(__instance);

        // Observe attempted writes, including same-value or skipped native
        // writes. Consume an owned one-use permit before lower-priority
        // prefixes or the native setter can invoke reentrant callbacks.
        [HarmonyPatch(typeof(BaseCharacterComponent), nameof(BaseCharacterComponent.control_enabled), MethodType.Setter)]
        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        internal static void ControlWritePrefix(BaseCharacterComponent __instance) =>
            DungeonPickerTransition.ObserveControlWrite(__instance);

        [HarmonyPatch(typeof(WorldGameObject), nameof(WorldGameObject.dont_update), MethodType.Setter)]
        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        internal static void DontUpdateWritePrefix(WorldGameObject __instance) =>
            DungeonPickerTransition.ObserveDontUpdateWrite(__instance);

        [HarmonyPatch(typeof(CameraTools), nameof(CameraTools.PlayFade),
            new[] { typeof(bool), typeof(GJCommons.VoidDelegate), typeof(float?), typeof(Color?) })]
        [HarmonyPrefix, HarmonyPriority(Priority.First)]
        internal static void FadePrefix() => DungeonPickerTransition.ObserveFade();
    }
}
