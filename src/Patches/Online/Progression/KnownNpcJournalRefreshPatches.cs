using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class KnownNpcJournalRefreshPatches
    {
        [HarmonyPatch(typeof(NPCsListGUI), nameof(NPCsListGUI.Open))]
        [HarmonyPrefix]
        internal static void Open_Prefix(NPCsListGUI __instance, out KnownNpcJournalRefresh.OpenScope __state) =>
            __state = KnownNpcJournalRefresh.OnOpening(__instance);

        [HarmonyPatch(typeof(NPCsListGUI), nameof(NPCsListGUI.Open))]
        [HarmonyPostfix]
        internal static void Open_Postfix(KnownNpcJournalRefresh.OpenScope __state, bool __runOriginal) =>
            KnownNpcJournalRefresh.OnOpened(__state, __runOriginal);

        [HarmonyPatch(typeof(NPCsListGUI), nameof(NPCsListGUI.Open))]
        [HarmonyFinalizer]
        internal static Exception Open_Finalizer(KnownNpcJournalRefresh.OpenScope __state, Exception __exception)
        {
            KnownNpcJournalRefresh.EndOpen(__state, __exception);
            return __exception;
        }

        [HarmonyPatch(typeof(BaseGUI), nameof(BaseGUI.Hide))]
        [HarmonyPrefix]
        internal static void Hide_Prefix(BaseGUI __instance) => KnownNpcJournalRefresh.OnHiding(__instance);

        [HarmonyPatch(typeof(KnownNPC), nameof(KnownNPC.SetQuestState))]
        [HarmonyPrefix]
        internal static void Task_Prefix(KnownNPC __instance, string task_id, out KnownNpcJournalRefresh.Mutation __state) =>
            __state = KnownNpcJournalRefresh.BeginTask(__instance, task_id);

        [HarmonyPatch(typeof(KnownNPC), nameof(KnownNPC.SetQuestState))]
        [HarmonyPostfix]
        internal static void Task_Postfix(KnownNpcJournalRefresh.Mutation __state) => KnownNpcJournalRefresh.EndMutation(__state);

        [HarmonyPatch(typeof(KnownNPC), nameof(KnownNPC.SetQuestState))]
        [HarmonyFinalizer]
        internal static Exception Task_Finalizer(KnownNpcJournalRefresh.Mutation __state, Exception __exception)
        {
            KnownNpcJournalRefresh.EndMutation(__state);
            return __exception;
        }

        [HarmonyPatch(typeof(KnownNPCList), nameof(KnownNPCList.GetOrCreateNPC))]
        [HarmonyPrefix]
        internal static void GetOrCreate_Prefix(KnownNPCList __instance, out KnownNpcJournalRefresh.Mutation __state) =>
            __state = KnownNpcJournalRefresh.BeginList(__instance);

        [HarmonyPatch(typeof(KnownNPCList), nameof(KnownNPCList.GetOrCreateNPC))]
        [HarmonyPostfix]
        internal static void GetOrCreate_Postfix(KnownNpcJournalRefresh.Mutation __state) => KnownNpcJournalRefresh.EndMutation(__state);

        [HarmonyPatch(typeof(KnownNPCList), nameof(KnownNPCList.GetOrCreateNPC))]
        [HarmonyFinalizer]
        internal static Exception GetOrCreate_Finalizer(KnownNpcJournalRefresh.Mutation __state, Exception __exception)
        {
            KnownNpcJournalRefresh.EndMutation(__state);
            return __exception;
        }

        [HarmonyPatch(typeof(KnownNPCList), nameof(KnownNPCList.RemoveNPC))]
        [HarmonyPrefix]
        internal static void Remove_Prefix(KnownNPCList __instance, out KnownNpcJournalRefresh.Mutation __state) =>
            __state = KnownNpcJournalRefresh.BeginList(__instance);

        [HarmonyPatch(typeof(KnownNPCList), nameof(KnownNPCList.RemoveNPC))]
        [HarmonyPostfix]
        internal static void Remove_Postfix(KnownNpcJournalRefresh.Mutation __state) => KnownNpcJournalRefresh.EndMutation(__state);

        [HarmonyPatch(typeof(KnownNPCList), nameof(KnownNPCList.RemoveNPC))]
        [HarmonyFinalizer]
        internal static Exception Remove_Finalizer(KnownNpcJournalRefresh.Mutation __state, Exception __exception)
        {
            KnownNpcJournalRefresh.EndMutation(__state);
            return __exception;
        }
    }
}
