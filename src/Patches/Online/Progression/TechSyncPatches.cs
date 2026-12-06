using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Characters;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class TechSyncPatches
    {
        internal sealed class PerkUnlockPatchState
        {
            internal bool RunOriginal;
            internal bool Changed;
            internal LivePersonalMutationAuthority.CallbackScope Scope;
        }

        internal sealed class UnlockTechPatchState
        {
            internal bool DuplicateSuppressed;
            internal StoryTechnologyRepairFlow.UnlockFrame RepairFrame;
        }

        private static void MarkDirty()
        {
            var sync = TechSync.Instance;
            if (sync == null) return;
            sync.MarkDirty();
        }

        [HarmonyPatch(typeof(GameSave), "UnlockTech")]
        [HarmonyPrefix]
        internal static bool UnlockTech_Prefix(
            GameSave __instance, string tech_id, out UnlockTechPatchState __state)
        {
            var sync = TechSync.Instance;
            __state = new UnlockTechPatchState
            {
                DuplicateSuppressed = sync?.ShouldSuppressDuplicateSharedTechUnlock(tech_id) == true
            };
            if (__state.DuplicateSuppressed)
                return false;

            __state.RepairFrame = StoryTechnologyRepairFlow.EnterNativeUnlock(__instance, tech_id);
            if (!__state.RepairFrame.IsCatalogRepair)
                sync?.NotifyTechUnlockStarting(tech_id);
            // A member that already holds the technology does not run native
            // UnlockTech again, so ApplyTech never runs twice. The postfix still
            // publishes the request, and the host reconfirms it without work.
            return sync?.ShouldSkipHeldTechOnMember(__instance, tech_id) != true;
        }

        [HarmonyPatch(typeof(GameSave), "UnlockTech")]
        [HarmonyPostfix]
        internal static void UnlockTech_Postfix(
            GameSave __instance, string tech_id, UnlockTechPatchState __state)
        {
            if (__state?.DuplicateSuppressed == true)
                return;

            MarkDirty();
            if (!StoryTechnologyRepairFlow.IsCatalogRepairUnlock(__instance, tech_id))
                TechSync.Instance?.BroadcastTechUnlock(tech_id);
        }

        [HarmonyPatch(typeof(GameSave), "UnlockTech")]
        [HarmonyFinalizer]
        internal static Exception UnlockTech_Finalizer(
            Exception __exception, UnlockTechPatchState __state)
        {
            try { __state?.RepairFrame?.Dispose(); }
            catch (Exception) { }
            return __exception;
        }

        [HarmonyPatch(typeof(GameSave), "UnlockPhrase")]
        [HarmonyPostfix]
        internal static void UnlockPhrase_Postfix() => MarkDirty();

        [HarmonyPatch(typeof(GameSave), "UnlockCraft")]
        [HarmonyPostfix]
        internal static void UnlockCraft_Postfix(GameSave __instance, string craft_id)
        {
            MarkDirty();
            TechSync.Instance?.BroadcastCraftUnlock(craft_id);
        }

        [HarmonyPatch(typeof(GameSave), "LockCraft")]
        [HarmonyPostfix]
        internal static void LockCraft_Postfix() => MarkDirty();

        [HarmonyPatch(typeof(GameSave), "LockCraftForever")]
        [HarmonyPostfix]
        internal static void LockCraftForever_Postfix() => MarkDirty();

        [HarmonyPatch(typeof(GameSave), "AddPhraseToBlackList")]
        [HarmonyPostfix]
        internal static void AddPhraseToBlackList_Postfix() => MarkDirty();

        [HarmonyPatch(typeof(GameSave), "UnlockTechBranch")]
        [HarmonyPostfix]
        internal static void UnlockTechBranch_Postfix() => MarkDirty();

        [HarmonyPatch(typeof(GameSave), "RevealHiddenTech")]
        [HarmonyPostfix]
        internal static void RevealHiddenTech_Postfix(GameSave __instance, string tech_id)
        {
            MarkDirty();
            if (!StoryTechnologyRepairFlow.IsCatalogRepairUnlock(__instance, tech_id))
                TechSync.Instance?.BroadcastTechReveal(__instance, tech_id);
        }

        [HarmonyPatch(typeof(GameSave), "MakeVisibleInvisibleTech")]
        [HarmonyPostfix]
        internal static void MakeVisibleInvisibleTech_Postfix() => MarkDirty();

        [HarmonyPatch(typeof(GameSave), "UnlockPerk")]
        [HarmonyPrefix]
        internal static bool UnlockPerk_Prefix(
            GameSave __instance, string perk_id,
            out PerkUnlockPatchState __state)
        {
            __state = new PerkUnlockPatchState { RunOriginal = false };
            LivePersonalMutationResolution resolution =
                LivePersonalMutationAuthority.TryCreateForLocalPlayer(
                    out LivePersonalMutationAuthority authority,
                    out string error);
            if (resolution == LivePersonalMutationResolution.OfflineOrPreSpawn)
            {
                __state.RunOriginal = true;
                return true;
            }
            if (resolution != LivePersonalMutationResolution.Authorized ||
                authority == null || !ReferenceEquals(__instance, authority.Save))
            {
                CoopMod.Logger.LogWarning(
                    "[TechSync] Refused online perk unlock without the current local save and actor: " +
                    StateOwnershipPolicy.BoundDiagnosticKey(error));
                return false;
            }

            if (!authority.TryEnterCallbackScope(
                    out LivePersonalMutationAuthority.CallbackScope scope,
                    out error))
            {
                CoopMod.Logger.LogWarning(
                    "[TechSync] Refused online perk unlock without a pinned actor: " +
                    StateOwnershipPolicy.BoundDiagnosticKey(error));
                return false;
            }
            __state.Scope = scope;

            if (!MixedCharacterLiveCustody.TryGetCurrent(
                    authority, out MixedCharacterLiveCustody custody,
                    out error))
            {
                CoopMod.Logger.LogWarning(
                    "[TechSync] Refused online perk unlock without mixed-stat custody: " +
                    StateOwnershipPolicy.BoundDiagnosticKey(error));
                return false;
            }

            if (!PerkBonusProjection.TryApplyRuntimePerkUnlock(
                    __instance, authority.Parameters, perk_id,
                    authority, custody,
                    authority.ValidateActive,
                    authority.IsStillCurrentPassive,
                    out bool changed, out error))
            {
                CoopMod.Logger.LogWarning(
                    "[TechSync] Refused online perk unlock: " +
                    StateOwnershipPolicy.BoundDiagnosticKey(error));
                return false;
            }
            __state.Changed = changed;
            return false;
        }

        [HarmonyPatch(typeof(GameSave), "UnlockPerk")]
        [HarmonyPostfix]
        internal static void UnlockPerk_Postfix(PerkUnlockPatchState __state)
        {
            if (__state == null) return;
            if (__state.RunOriginal || __state.Changed)
                MarkDirty();
        }

        [HarmonyPatch(typeof(GameSave), "UnlockPerk")]
        [HarmonyFinalizer]
        internal static Exception UnlockPerk_Finalizer(
            Exception __exception, PerkUnlockPatchState __state)
        {
            try { __state?.Scope?.Dispose(); }
            catch (Exception) { }
            return __exception;
        }

        // The member's purchase prefix lives in TechPurchasePatches. The host and
        // offline play run the native purchase, and this postfix marks the save dirty.
        [HarmonyPatch(typeof(GameSave), "BuyTech")]
        [HarmonyPostfix]
        internal static void BuyTech_Postfix() => MarkDirty();

        // Before the native open marks the window as seen on the local player.
        [HarmonyPatch(typeof(TutorialGUI), nameof(TutorialGUI.Open))]
        [HarmonyPrefix]
        internal static void TutorialGUI_Open_Prefix(string id) =>
            TechSync.Instance?.NoteTutorialOpening(id);

        [HarmonyPatch(typeof(TutorialGUI), nameof(TutorialGUI.Open))]
        [HarmonyPostfix]
        internal static void TutorialGUI_Open_Postfix(string id)
        {
            var sync = TechSync.Instance;
            sync?.NotifyTutorialPopupOpened(id);
            sync?.BroadcastTutorialPresentation(id);
        }

        [HarmonyPatch(typeof(TechUnlockDialogGUI), nameof(TechUnlockDialogGUI.Open))]
        [HarmonyPostfix]
        internal static void TechUnlockDialogGUI_Open_Postfix(
            TechDefinition tech,
            bool forced_unlock,
            bool reveal_tech,
            bool show_tech_tree_after,
            bool pseudotech)
        {
            TechSync.Instance?.NotifyTechPopupOpened(
                tech,
                forced_unlock,
                reveal_tech,
                show_tech_tree_after,
                pseudotech);
        }

        [HarmonyPatch(typeof(BaseGUI), nameof(BaseGUI.Hide))]
        [HarmonyPrefix]
        internal static void BaseGUI_Hide_Prefix(BaseGUI __instance)
        {
            TechSync.Instance?.NotifyPresentationClosing(__instance);
        }

        [HarmonyPatch(typeof(TutorialGUI), nameof(TutorialGUI.Hide))]
        [HarmonyPostfix]
        internal static void TutorialGUI_Hide_Postfix()
        {
            TechSync.Instance?.NotifyTutorialPopupHidden();
        }

        /// <summary>
        /// A member does not add to the host's blacklist itself. The call is
        /// handed to the host (gamelogics.request:v1), which applies it once and
        /// broadcasts the list in slot 10. The native call returns false here.
        /// </summary>
        [HarmonyPatch(typeof(GameLogics), "AddToBlackList")]
        [HarmonyPrefix]
        internal static bool GameLogics_AddToBlackList_Prefix(string logic_id, ref bool __result)
        {
            if (!GameLogicsRequestRoute.RoutesHere())
                return true;

            GameLogicsRequestRoute.HandOffBlackList(logic_id);
            __result = false;
            return false;
        }

        [HarmonyPatch(typeof(GameLogics), "AddToBlackList")]
        [HarmonyPostfix]
        internal static void GameLogics_AddToBlackList_Postfix() => MarkDirty();
    }
}
