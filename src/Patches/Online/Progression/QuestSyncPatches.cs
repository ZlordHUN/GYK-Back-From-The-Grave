using HarmonyLib;
using System;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class QuestSyncPatches
    {
        private static void MarkDirty()
        {
            var sync = GraveyardKeeperCoop.Multiplayer.QuestSync.Instance;
            if (sync == null) return;
            sync.MarkDirty();
        }

        [HarmonyPatch(typeof(QuestSystem), "InitQuestSystem")]
        [HarmonyPostfix]
        internal static void InitQuestSystem_Postfix()
        {
            GraveyardKeeperCoop.Multiplayer.StoryCatalogRuntime
                .ValidateAllQuestDefinitions();
        }

        [HarmonyPatch(typeof(GameSave), "OnMetNPC")]
        [HarmonyPrefix]
        internal static void OnMetNPC_Prefix(string npc_id)
        {
            var sync = GraveyardKeeperCoop.Multiplayer.QuestSync.Instance;
            if (sync == null) return;
            sync.SendMetNpcEvent(npc_id);
            MarkDirty();
        }

        // The native task state is set at once, on every machine; this prefix does not stop it. The host records the
        // state in its ledger and announces it (subtype 1). A member asks the host on the host command route, and the
        // host's announcement later repeats the state the member already holds, which changes nothing.
        [HarmonyPatch(typeof(GameSave), "SetTaskState")]
        [HarmonyPrefix]
        internal static void SetTaskState_Prefix(GameSave __instance, string npc_id, string task_id, KnownNPC.TaskState.State state, Action on_finished)
        {
            // Notes that this game showed the state, so a later host announcement of it is a plain repeat.
            GraveyardKeeperCoop.Multiplayer.QuestSync.NoteTaskStatePresented(__instance, npc_id, task_id, state);
            GraveyardKeeperCoop.Multiplayer.QuestSync.ApplyTaskMilestones(
                npc_id,
                task_id,
                state,
                GraveyardKeeperCoop.Multiplayer.QuestSideEffectSync.CaptureCurrentSessionCheck(),
                recordPersonalReceiptsOnly: true);
            var sync = GraveyardKeeperCoop.Multiplayer.QuestSync.Instance;
            if (sync == null) return;
            var online = GraveyardKeeperCoop.Network.OnlineCoopManager.Instance;
            if (online != null && online.IsOnlineCoopEnabled && online.IsHost)
            {
                sync.RecordHostNativeTaskState(npc_id, task_id, (int)state);
                sync.SendTaskStateEvent(npc_id, task_id, (int)state);
            }
            else
            {
                sync.TryRequestTaskState(npc_id, task_id, (int)state);
            }
            MarkDirty();
        }

        [HarmonyPatch(typeof(KnownNPCList), "RemoveNPC")]
        [HarmonyPrefix]
        internal static void RemoveNPC_Prefix(string npc_id)
        {
            var sync = GraveyardKeeperCoop.Multiplayer.QuestSync.Instance;
            if (sync == null) return;
            sync.SendRemoveNpcEvent(npc_id);
            MarkDirty();
        }

        // A member's start is the host's to decide. The request goes on the host command route; when the host commits
        // it, the member's own game runs the native start once, through the one call the request allows, and the
        // host's announcement of that start is absorbed on the member. Any other member start is only requested. A
        // host, or a game that is not online, runs the start as before; the host's postfix below records and announces it.
        [HarmonyPatch(typeof(QuestSystem), "StartQuest")]
        [HarmonyPrefix]
        internal static bool StartQuest_Prefix(QuestSystem __instance, QuestDefinition quest, out bool __state)
        {
            __state = false;
            if (quest == null) return true;
            var sync = GraveyardKeeperCoop.Multiplayer.QuestSync.Instance;
            var online = GraveyardKeeperCoop.Network.OnlineCoopManager.Instance;
            if (sync == null || online == null || !online.IsOnlineCoopEnabled || online.IsHost) return true;
            // The route binds this request to the current save, QuestSystem and exact definition. A held call also
            // marks __state so Harmony does not run the postfix for a native start that never happened.
            bool runOriginal = sync.MemberStartQuestPrefix(__instance, quest);
            __state = !runOriginal;
            return runOriginal;
        }

        [HarmonyPatch(typeof(QuestSystem), "StartQuest")]
        [HarmonyPostfix]
        internal static void StartQuest_Postfix(QuestDefinition quest, bool __state)
        {
            if (__state || quest == null) return;
            GraveyardKeeperCoop.Multiplayer.StoryCatalogRuntime
                .ObserveQuestStarted(quest, remote: false);
            GraveyardKeeperCoop.Multiplayer.QuestSideEffectSync
                .OnLocalQuestStarted(quest.id);
            var sync = GraveyardKeeperCoop.Multiplayer.QuestSync.Instance;
            if (sync == null) return;
            sync.RecordHostNativeQuestLifecycle(quest.id, false, false);
            sync.SendQuestStartEvent(quest.id);
            MarkDirty();
        }

        // The end is the host's to decide too: a member requests it on the host command route with the outcome its
        // game shows. When the host commits that request, the member's own game runs the native end once, with the
        // committed outcome, through the one call the request allows; every other member end is requested.
        [HarmonyPatch(typeof(QuestSystem), "EndQuest")]
        [HarmonyPrefix]
        internal static bool EndQuest_Prefix(QuestSystem __instance, QuestState __0, out bool __state)
        {
            __state = false;
            QuestState q_to_end = __0;
            if (q_to_end?.definition == null)
            {
                __state = true;
                return true;
            }
            var sync = GraveyardKeeperCoop.Multiplayer.QuestSync.Instance;
            var online = GraveyardKeeperCoop.Network.OnlineCoopManager.Instance;
            if (sync == null || online == null || !online.IsOnlineCoopEnabled || online.IsHost) return true;
            // Native has already removed the exact state from its active/ending queue. Keep a copy on the current
            // save while the host decides, then let OnEndScriptFinished release this queue step. __state suppresses
            // the postfix for the call that never ran.
            bool runOriginal = sync.MemberEndQuestPrefix(__instance, q_to_end, out bool allowNative);
            __state = !runOriginal || !allowNative;
            return runOriginal;
        }

        [HarmonyPatch(typeof(QuestSystem), "EndQuest")]
        [HarmonyPostfix]
        internal static void EndQuest_Postfix(QuestSystem __instance, QuestState __0, bool __state)
        {
            if (__state) return;
            QuestState q_to_end = __0;
            if (q_to_end?.definition == null) return;
            var sync = GraveyardKeeperCoop.Multiplayer.QuestSync.Instance;
            sync?.CloseMemberNativeEndScope(__instance, q_to_end);
            GraveyardKeeperCoop.Multiplayer.StoryCatalogRuntime
                .ObserveQuestEnded(
                    q_to_end.definition,
                    q_to_end.state == QuestState.State.Succeeded,
                    remote: false);
            if (q_to_end.state == QuestState.State.Succeeded)
            {
                GraveyardKeeperCoop.Multiplayer.QuestSideEffectSync
                    .OnLocalQuestSucceeded(q_to_end.definition.id);
            }
            if (sync == null) return;
            bool succeeded = q_to_end.state == QuestState.State.Succeeded;
            sync.RecordHostNativeQuestLifecycle(q_to_end.definition.id, true, succeeded);
            sync.SendQuestEndEvent(q_to_end.definition.id, succeeded);
            MarkDirty();
        }

        [HarmonyPatch(typeof(QuestSystem), "EndQuest")]
        [HarmonyFinalizer]
        internal static Exception EndQuest_Finalizer(Exception __exception, QuestSystem __instance, QuestState __0)
        {
            GraveyardKeeperCoop.Multiplayer.QuestSync.Instance?.CloseMemberNativeEndScope(__instance, __0);
            return __exception;
        }
    }
}
