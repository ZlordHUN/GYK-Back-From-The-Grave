using System;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(CraftComponent), "ProcessFinishedCraft")]
    internal static class CraftFinishedProgressionSyncPatch
    {
        static bool Prefix(CraftComponent __instance, out CraftSync.NativeCraftCompletionScope __state)
        {
            __state = null;
            // Zero-time automatic recipes finish inside CraftReally, before its
            // postfix can publish the paid selection. Guard this path as well.
            if (!CraftSync.MayCompleteNativeCraft(__instance)) return false;
            // P2EH-S3: the soul extractor graph reads craft_started_from_gc at the end event. The host sets it here for a
            // guest's Global Craft Control extraction, before the finish runs the end event and End clears gratitude.
            CraftSync.MarkSoulExtractorGlobalControl(__instance);
            __state = CraftSync.BeginNativeCraftCompletion(__instance);
            return true;
        }

        static void Postfix(CraftComponent __instance, CraftSync.NativeCraftCompletionScope __state, bool __runOriginal)
        {
            CraftSync.FinishNativeCraftCompletion(__instance, __state, __runOriginal);
        }

        static Exception Finalizer(Exception __exception, CraftSync.NativeCraftCompletionScope __state)
        {
            CraftSync.AbortNativeCraftCompletion(__state);
            return __exception;
        }
    }

    [HarmonyPatch(typeof(GameSave), "OnFinishedCraft")]
    internal static class NativeCraftBookkeepingPatch
    {
        static void Prefix(GameSave __instance, CraftDefinition craft, out CraftSync.NativeCraftBookkeepingScope __state)
        {
            __state = CraftSync.BeginNativeCraftBookkeeping(__instance, craft);
        }

        static void Postfix(GameSave __instance, CraftDefinition craft,
            CraftSync.NativeCraftBookkeepingScope __state, bool __runOriginal)
        {
            // Another patch may rewrite the argument after our prefix. Only
            // the exact invocation we captured can supply completion evidence.
            if (!ReferenceEquals(__state?.Save, __instance) || !ReferenceEquals(__state?.Craft, craft))
            {
                CraftSync.AbortNativeCraftBookkeeping(__state);
                return;
            }
            if (__runOriginal) CraftSync.NoteHostNativeCraftFinished(__state);
            CraftSync.FinishNativeCraftBookkeeping(__state, __runOriginal);
        }

        static Exception Finalizer(Exception __exception, CraftSync.NativeCraftBookkeepingScope __state)
        {
            CraftSync.AbortNativeCraftBookkeeping(__state);
            return __exception;
        }
    }
}
