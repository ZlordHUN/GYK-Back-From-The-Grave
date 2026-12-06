using System;
using System.Reflection;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(ChestGUI), "MoveItem", new Type[]
    {
        typeof(Item),
        typeof(int),
        typeof(bool),
        typeof(Item),
        typeof(bool)
    })]
    internal static class ChestGuiMoveItemOperationPatch
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance |
            BindingFlags.NonPublic;

        // ChestGUI.MoveItem reads these private references again when moving
        // through MultiInventory. Cache exact-typed accessors once; if a game
        // update changes or removes any binding, interception fails closed.
        private static readonly AccessTools.FieldRef<ChestGUI, WorldGameObject>
            NativeChestObjectField = CreateFieldRef<WorldGameObject>("_chest_obj");
        private static readonly AccessTools.FieldRef<ChestGUI, MultiInventory>
            NativePlayerInventoryField = CreateFieldRef<MultiInventory>("_player_inventory");
        private static readonly AccessTools.FieldRef<ChestGUI, MultiInventory>
            NativeChestInventoryField = CreateFieldRef<MultiInventory>("_chest_inventory");

        internal static bool HasExactNativeBindings(
            ChestGUI gui,
            WorldGameObject chest,
            MultiInventory playerInventory,
            MultiInventory chestInventory)
        {
            if (gui == null || chest == null || playerInventory == null ||
                chestInventory == null || NativeChestObjectField == null ||
                NativePlayerInventoryField == null ||
                NativeChestInventoryField == null)
                return false;

            try
            {
                return ReferenceEquals(NativeChestObjectField(gui), chest) &&
                    ReferenceEquals(NativePlayerInventoryField(gui), playerInventory) &&
                    ReferenceEquals(NativeChestInventoryField(gui), chestInventory);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static AccessTools.FieldRef<ChestGUI, TField> CreateFieldRef<TField>(
            string name)
        {
            try
            {
                FieldInfo field = typeof(ChestGUI).GetField(name, PrivateInstance);
                if (field == null || field.FieldType != typeof(TField) ||
                    field.IsStatic || field.IsInitOnly)
                    return null;
                return AccessTools.FieldRefAccess<ChestGUI, TField>(field);
            }
            catch (Exception)
            {
                return null;
            }
        }

        [HarmonyPrefix]
        private static bool Prefix(
            ChestGUI __instance,
            WorldGameObject ____chest_obj,
            Item item,
            int count,
            bool to_chest,
            Item from_bag,
            bool after_item_count_gui,
            MultiInventory ____player_inventory,
            MultiInventory ____chest_inventory,
            out InventorySync.ChestMoveCapture __state)
        {
            InventorySync owner = InventorySync.Instance;
            if (owner == null)
            {
                __state = null;
                return true;
            }

            return owner.TryBeginChestMove(
                __instance,
                ____chest_obj,
                item,
                count,
                to_chest,
                after_item_count_gui,
                from_bag,
                ____player_inventory,
                ____chest_inventory,
                out __state);
        }

        [HarmonyPostfix]
        private static void Postfix(
            InventorySync.ChestMoveCapture __state)
        {
            __state?.OwnerSync?.CompleteChestMove(__state);
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(
            Exception __exception,
            InventorySync.ChestMoveCapture __state)
        {
            __state?.OwnerSync?.CompleteChestMove(
                __state,
                nativeFailure: __exception != null);
            return __exception;
        }
    }
}
