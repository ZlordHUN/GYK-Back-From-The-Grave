using System;
using System.Collections.Generic;
using FlowCanvas;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Replayed story graphs on an observer never write a personal key (note FD, decisions 96 and 102). The guards read the
    /// node on the running frame (the AddFlowInput prefix) and the replay mark of its graph (ObserverReplayMarks). A personal
    /// write is skipped only inside a marked replay; campaign, session-runtime and derived keys pass; an unclassified key is
    /// skipped. Nothing outside a replay changes. Flow_PlayerEnable stays unguarded: a mirrored cutscene needs the observer
    /// lock, and it writes no key.
    /// </summary>
    [HarmonyPatch(typeof(FlowNode))]
    internal static class ObserverReplayFlowPatches
    {
        private static readonly Type[] PersonalParamNodes =
        {
            typeof(Flow_AddMoney),
            typeof(Flow_LockTeleports),
            typeof(Flow_ResetItemCooldown),
            typeof(Flow_SetPlayerParam),
            typeof(Flow_ShowWGOQuality),
        };

        // Flow_AddPlayerParam is named by its class name only: its catalogue site stays CampaignBodyCapacityFlowProducerPatches.cs.
        private const string AddPlayerParamNode = "Flow_AddPlayerParam";

        // Flow_RemoveItemFromInventory is named by its class name only, so its catalogue row keeps its status (a typeof
        // reference would make the script effect catalogue count it as a guarded node here).
        private const string RemoveItemFromInventoryNode = "Flow_RemoveItemFromInventory";

        private static readonly Type[] PersonalItemNodes =
        {
            typeof(Flow_AddObjCraftItemsToPlayer),
            typeof(Flow_UseItemFromInventory),
        };

        private static readonly HashSet<string> LoggedSkips = new HashSet<string>(StringComparer.Ordinal);

        internal static bool ParamWriteSkipped(string key)
        {
            bool personalNode = ObserverReplayMarks.TopNodeIsAny(PersonalParamNodes) ||
                ObserverReplayMarks.TopNodeNameIs(AddPlayerParamNode);
            if (!personalNode || !ObserverReplayMarks.ReplayCausedNow())
                return false;
            ObserverParamKeyClass keyClass = ClassifyParamKey(key);
            bool skipped = ObserverReplayPolicy.ParamWriteSkipped(true, keyClass);
            if (skipped)
                LogSkipOnce("param '" + key + "' (" + keyClass + ")");
            return skipped;
        }

        internal static bool PlayerParamWriteSkipped(WorldGameObject target, string key)
        {
            if (target == null || !ReferenceEquals(target, MainGame.me?.player))
                return false;
            return ParamWriteSkipped(key);
        }

        internal static bool ItemParamWriteSkipped(Item item, string key)
        {
            if (!ObserverReplayMarks.TopNodeIsAny(PersonalParamNodes) && !ObserverReplayMarks.TopNodeNameIs(AddPlayerParamNode))
                return false;
            bool localItem = item != null && ReferenceEquals(item, MainGame.me?.player?.data);
            bool replayCaused = ObserverReplayMarks.ReplayCausedNow();
            ObserverParamKeyClass keyClass = localItem && replayCaused ? ClassifyParamKey(key) : ObserverParamKeyClass.Unclassified;
            bool skipped = ObserverReplayPolicy.ItemParamWriteSkipped(localItem, replayCaused, keyClass);
            if (skipped)
                LogSkipOnce("param '" + key + "' on the local player's item data (" + keyClass + ")");
            return skipped;
        }

        internal static bool PlayerItemWriteSkipped(WorldGameObject target)
        {
            if (target == null || !ReferenceEquals(target, MainGame.me?.player))
                return false;
            bool skipped = ObserverReplayMarks.TopNodeIsAny(PersonalItemNodes) &&
                ObserverReplayPolicy.ItemWriteSkipped(ObserverReplayMarks.ReplayCausedNow());
            if (skipped)
                LogSkipOnce("item write (" + ObserverReplayMarks.TopNodeName() + ")");
            return skipped;
        }

        // A replayed script's removal of an item from the local player's own inventory is skipped. The decision is
        // ObserverReplayPolicy.ItemRemovalFenced (run by ObserverReplayMarkTests): the node on the running frame must be
        // Flow_RemoveItemFromInventory, the container must be the local player's data item, and the frame must be replay-caused.
        // A removal from any other object, or by a script nobody replays, is not decided here. This glue only gathers the facts.
        internal static bool ItemRemovalSkipped(Item container, Item item)
        {
            bool skipped = ObserverReplayPolicy.ItemRemovalFenced(
                ObserverReplayMarks.TopNodeNameIs(RemoveItemFromInventoryNode),
                container, MainGame.me?.player?.data, ObserverReplayMarks.ReplayCausedNow);
            if (skipped)
                LogSkipOnce("item removal '" + (item == null ? "none" : item.id) + "' from the local player's inventory (" + RemoveItemFromInventoryNode + ")");
            return skipped;
        }

        private static ObserverParamKeyClass ClassifyParamKey(string key)
        {
            try
            {
                switch (StateOwnershipPolicy.ClassifyPlayerGameResParameter(key).Ownership)
                {
                    case StateOwnershipKind.Campaign:
                        return ObserverParamKeyClass.Campaign;
                    case StateOwnershipKind.SessionRuntime:
                        return ObserverParamKeyClass.SessionRuntime;
                    case StateOwnershipKind.Derived:
                        return ObserverParamKeyClass.Derived;
                    case StateOwnershipKind.Character:
                        return ObserverParamKeyClass.Personal;
                    case StateOwnershipKind.LocalConfiguration:
                        return ObserverParamKeyClass.LocalConfiguration;
                    case StateOwnershipKind.ContextualSplit:
                        return ObserverParamKeyClass.ContextualSplit;
                    default:
                        return ObserverParamKeyClass.Unclassified;
                }
            }
            catch (Exception)
            {
                // A key that cannot be classified fails closed inside a replay.
                return ObserverParamKeyClass.Unclassified;
            }
        }

        internal static void LogSkipOnce(string what)
        {
            if (!LoggedSkips.Add(what))
                return;
            try
            {
                CoopMod.Logger.LogInfo("[ObserverReplay] Skipped a personal write in a replayed graph: " + what);
            }
            catch (Exception)
            {
            }
        }

        // The spend fence reads the replay mark through a signal (see PlayerParamSyncPatches.RemoveSmartRes_Prefix). Harmony runs
        // this once per patch class before it patches. It never vetoes the class.
        [HarmonyPrepare]
        internal static bool RegisterObserverSpendSignal()
        {
            ObserverSpendSignals.RegisterReplayCaused(ObserverReplayMarks.ReplayCausedNow);
            return true;
        }

        // The frame stack: every flow input runs through this wrapper, so the node is known while its handler writes.
        [HarmonyPatch(typeof(FlowNode), nameof(FlowNode.AddFlowInput), new[] { typeof(string), typeof(FlowHandler), typeof(string) })]
        [HarmonyPrefix]
        internal static void AddFlowInput_Prefix(FlowNode __instance, ref FlowHandler pointer)
        {
            pointer = ObserverReplayMarks.WrapHandler(__instance, pointer);
        }

        // A marked script ends with its termination.
        [HarmonyPatch(typeof(CustomFlowScript), nameof(CustomFlowScript.TerminateMe))]
        [HarmonyPrefix]
        internal static void TerminateMe_Prefix(CustomFlowScript __instance)
        {
            ObserverReplayMarks.EndReplay(__instance);
        }

        // A script that a replayed node starts (Flow_RunScript) is marked before any of its nodes runs.
        [HarmonyPatch(typeof(GS), nameof(GS.RunFlowScript))]
        [HarmonyPostfix]
        internal static void RunFlowScript_Postfix(CustomFlowScript __result)
        {
            ObserverReplayMarks.InheritFromCurrent(__result);
        }

        [HarmonyPatch(typeof(WorldGameObject), "SetParam", typeof(string), typeof(float))]
        [HarmonyPrefix]
        internal static bool WorldSetParam_Prefix(WorldGameObject __instance, string param_name)
        {
            return !PlayerParamWriteSkipped(__instance, param_name);
        }

        [HarmonyPatch(typeof(WorldGameObject), "AddToParams", typeof(string), typeof(float))]
        [HarmonyPrefix]
        internal static bool WorldAddToParams_Prefix(WorldGameObject __instance, string param_name)
        {
            return !PlayerParamWriteSkipped(__instance, param_name);
        }

        // Flow_LockTeleports and Flow_ShowWGOQuality write the player's own Item data (MainGame.me.player.data). Only that Item is
        // checked; every other Item passes untouched.
        [HarmonyPatch(typeof(Item), "SetParam", typeof(string), typeof(float))]
        [HarmonyPrefix]
        internal static bool ItemSetParam_Prefix(Item __instance, string param_name)
        {
            return !ItemParamWriteSkipped(__instance, param_name);
        }

        [HarmonyPatch(typeof(WorldGameObject), "AddToInventory", typeof(List<Item>))]
        [HarmonyPrefix]
        internal static bool AddToInventory_Prefix(WorldGameObject __instance, ref bool __result)
        {
            if (!PlayerItemWriteSkipped(__instance))
                return true;
            __result = false;
            return false;
        }

        [HarmonyPatch(typeof(WorldGameObject), "UseItemFromInventory")]
        [HarmonyPrefix]
        internal static bool UseItemFromInventory_Prefix(WorldGameObject __instance, ref GameRes __result)
        {
            if (!PlayerItemWriteSkipped(__instance))
                return true;
            __result = null;
            return false;
        }

        // Flow_RemoveItemFromInventory takes an item from a WGO's data item. The fence runs first, ahead of the scene-write lane's
        // own prefix on this method, which only takes shared objects and never the local player's data.
        [HarmonyPatch(typeof(Item), "RemoveItem", new[] { typeof(Item), typeof(int), typeof(Item) })]
        [HarmonyPriority(Priority.First)]
        [HarmonyPrefix]
        internal static bool RemoveItem_Prefix(Item __instance, Item item, ref bool __result)
        {
            if (!ItemRemovalSkipped(__instance, item))
                return true;
            __result = false;
            return false;
        }
    }
}
