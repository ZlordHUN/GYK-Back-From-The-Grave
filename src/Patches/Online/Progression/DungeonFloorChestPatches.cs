using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Records floor containers after the native draw of a room has spawned them (decision 108, slice d-floor4
    /// part a). A postfix only: the native spawn, refill and order are unchanged. Single-player draws return at
    /// once. The record is passive; an exception here is logged and never reaches the native draw.
    /// </summary>
    [HarmonyPatch(typeof(DungeonRoomInterior), "DrawRoom")]
    internal static class DungeonFloorChestSpawnPatch
    {
        [HarmonyPostfix]
        internal static void Postfix(DungeonRoomInterior __instance, Transform parent, Vector2 offset)
        {
            if (OnlineCoopManager.Instance?.IsOnlineCoopEnabled != true) return;
            try
            {
                DungeonFloorChestRegistrar.RecordDrawnRoom(parent?.GetComponent<TextureDrawer>(), __instance, offset);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[DungeonFloorChests] Could not record a drawn floor container: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// Forgets recorded floor containers when their floor is destroyed (a redraw records them again) and when a
    /// world ends. Prefixes only: each one clears passive records and never changes the native call.
    /// </summary>
    [HarmonyPatch]
    internal static class DungeonFloorChestLifetimePatches
    {
        [HarmonyPatch(typeof(TextureDrawer), "DestroyTiles")]
        [HarmonyPrefix]
        internal static void DestroyTiles_Prefix(TextureDrawer __instance) =>
            DungeonFloorChestRegistrar.RemoveRoot(__instance);

        [HarmonyPatch(typeof(SaveSlotsMenuGUI), "PrepareScene")]
        [HarmonyPrefix]
        internal static void PrepareScene_Prefix() => DungeonFloorChestRegistrar.Clear();

        [HarmonyPatch(typeof(OnlineCoopManager), "DisableOnlineCoop")]
        [HarmonyPrefix]
        internal static void DisableOnlineCoop_Prefix() => DungeonFloorChestRegistrar.Clear();
    }
}
