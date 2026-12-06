using System;
using System.Collections.Generic;
using DungeonGenerator;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    // Mirror hooks (decision 97, slice d-floor2b3). An occupant of a floor creates none of the holder's
    // mobs natively. Both MobSpawner.ActivateSpawner overloads are gated (MobSpawner.cs, about :11 and :112).
    // A mirror never runs the native death path, so it creates no drops and no reward. The rules are in
    // DungeonMirror.cs, and the glue is in DungeonMirrorSync.cs.
    [HarmonyPatch]
    internal static class DungeonMirrorSpawnerPatches
    {
        [HarmonyPatch(typeof(MobSpawner), "ActivateSpawner", new Type[] { typeof(int), typeof(List<SavedDungeonObject>) })]
        [HarmonyPrefix]
        internal static bool ActivateSpawner_Prefix(MobSpawner __instance, int dungeon_level)
        {
            return !DungeonMirrorSync.SuppressNativeMobs(__instance, dungeon_level, true);
        }

        [HarmonyPatch(typeof(MobSpawner), "ActivateSpawner", new Type[0])]
        [HarmonyPrefix]
        internal static bool ActivateSpawnerStory_Prefix(MobSpawner __instance)
        {
            return !DungeonMirrorSync.SuppressStoryMobs(__instance);
        }
    }

    [HarmonyPatch]
    internal static class DungeonMirrorDeathPatches
    {
        [HarmonyPatch(typeof(WorldGameObject), "DoPreZeroHPActivity")]
        [HarmonyPrefix]
        internal static bool DoPreZeroHPActivity_Prefix(WorldGameObject __instance)
        {
            return !DungeonMirrorMarks.IsMirror(__instance);
        }

        [HarmonyPatch(typeof(WorldGameObject), "DoZeroHPActivity")]
        [HarmonyPrefix]
        internal static bool DoZeroHPActivity_Prefix(WorldGameObject __instance)
        {
            return !DungeonMirrorMarks.IsMirror(__instance);
        }
    }
}
