using System;
using System.Collections.Generic;
using System.Reflection;
using FlowCanvas.Nodes;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Operations;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Part 2 of notes FG, settled by note FJ: the tavern sale (Flow_DoTavernSellings, graph tavern_sellings). The sale is the
    /// host's own run of the tavern_sellings logic. A member's timer is held, and its forced run goes to the host (gamelogics.request:v1).
    /// If a guest's own run of the node happens, it is inert: the node's cellar read is held empty, so its outputs are zero, and it sends
    /// nothing. The host's run stays the native node. The native node is <c>typeof(FlowCanvas.Nodes.Flow_DoTavernSellings)</c>.
    /// </summary>
    [HarmonyPatch(typeof(WorldZone))]
    internal static class TavernSalesPatches
    {
        /// <summary>The zone that holds the tavern's cellar inventories, read by the sale.</summary>
        internal const string CellarZoneId = "player_tavern_cellar";

        private static bool guestRunHeld;

        /// <summary>Flow_DoTavernSellings, before its body: a guest's run holds its cellar read. The host's run is not held.</summary>
        internal static void SaleBegin()
        {
            guestRunHeld = false;
            if (SceneWriteLive.IsGuestRun())
                guestRunHeld = true;
        }

        /// <summary>Flow_DoTavernSellings, after its body: the hold ends with the node's run.</summary>
        internal static void SaleEnd()
        {
            guestRunHeld = false;
        }

        /// <summary>True while a guest's sale run holds the cellar read.</summary>
        internal static bool CellarReadHeld(WorldZone zone)
        {
            return guestRunHeld && zone != null && zone.id == CellarZoneId;
        }

        [HarmonyPatch(typeof(WorldZone), "GetMultiInventory")]
        [HarmonyPrefix]
        internal static bool GetMultiInventory_Prefix(WorldZone __instance, ref List<Inventory> __result)
        {
            if (!CellarReadHeld(__instance))
                return true;
            __result = new List<Inventory>();
            return false;
        }
    }

    /// <summary>Flow_DoTavernSellings: the hold wraps the node's body (the sale's cellar read), on its RegisterPorts callback.</summary>
    [HarmonyPatch]
    internal static class TavernSalesCapture
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            MethodInfo callback = StoryFlowSharedWritePatches.FindRegisterPortsCallback(typeof(Flow_DoTavernSellings));
            if (callback != null) yield return callback;
        }

        [HarmonyPrefix]
        internal static void Prefix()
        {
            TavernSalesPatches.SaleBegin();
        }

        [HarmonyPostfix]
        internal static void Postfix()
        {
            TavernSalesPatches.SaleEnd();
        }

        /// <summary>
        /// The hold ends when the node's body throws, because the Postfix does not run then. The exception is returned
        /// unchanged, so the native behaviour of the throw is kept.
        /// </summary>
        [HarmonyFinalizer]
        internal static Exception Finalizer(Exception __exception)
        {
            if (__exception != null)
                TavernSalesPatches.SaleEnd();
            return __exception;
        }
    }
}
