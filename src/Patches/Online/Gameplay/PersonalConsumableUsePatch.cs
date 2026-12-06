using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(
        typeof(WorldGameObject),
        nameof(WorldGameObject.UseItemFromInventory),
        new Type[]
        {
            typeof(Item),
            typeof(Nullable<Vector3>),
            typeof(Item)
        })]
    internal static class PersonalConsumableUsePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(
            WorldGameObject __instance,
            Item item,
            Vector3? effect_bubble_pos,
            Item use_from_bag,
            ref GameRes __result)
        {
            if (InventorySync.Instance?.TryDeferPersonalConsumableUse(
                    __instance,
                    item,
                    effect_bubble_pos,
                    use_from_bag) != true)
            {
                return true;
            }

            __result = new GameRes();
            return false;
        }
    }
}
