using System;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class QuestRewardTransitionPatches
    {
        [HarmonyPatch(typeof(QuestSystem), "OnQuestSucceed")]
        [HarmonyPrefix]
        internal static void OnQuestSucceed_Prefix(QuestSystem __instance,
            QuestState __0, out NativeQuestRewardTransitions.CompletionScope __state)
        {
            __state = NativeQuestRewardTransitions.BeginCompletion(__instance, __0);
        }

        [HarmonyPatch(typeof(QuestSystem), "OnQuestSucceed")]
        [HarmonyFinalizer]
        internal static Exception OnQuestSucceed_Finalizer(Exception __exception,
            NativeQuestRewardTransitions.CompletionScope __state)
        {
            __state?.Dispose();
            return __exception;
        }

        [HarmonyPatch(typeof(QuestSystem), "GiveReward")]
        [HarmonyPrefix]
        internal static bool GiveReward_Prefix(QuestSystem __instance,
            bool succeed, QuestDefinition quest)
        {
            return !NativeQuestRewardTransitions.TryApplyReward(
                __instance, succeed, quest);
        }
    }
}
