using System;
using System.IO;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Ownership;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Gate the real native mixed-save boundaries while a lobby is active,
    /// including initial loading before OnlineCoopManager is enabled. Solo
    /// serialization remains vanilla. The early platform gates run before any
    /// slot preparation, scheduling or file write; codec/install backstops also
    /// protect direct native callers.
    /// </summary>
    [HarmonyPatch]
    public static partial class CampaignSaveManifestPatches
    {
        static partial void TryForkManagedCampaignSave(SaveSlotData slot, GameSave save,
            PlatformSpecific.OnSaveCompleteDelegate onComplete, ref bool forked);

        internal static bool CanUseNativeSaveType()
        {
            return !IsOnlineBoundary() || (CampaignSaveFieldBoundary.EnsureCoverage() &&
                CampaignMapStateBoundary.CanUseNativeType(out _) &&
                CampaignNestedStateBoundary.CanUseNativeTypes(out _) &&
                NativeFullSaveGraphBoundary.CanUseNativeTypes(out _));
        }

        [HarmonyPatch(typeof(PlatformSpecific), "SaveGame")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool SaveGame_Prefix(
            GameSave save, PlatformSpecific.OnSaveCompleteDelegate on_complete,
            bool __runOriginal = true, SaveSlotData slot = null)
        {
            // HarmonyX keeps running later prefixes after an earlier prefix
            // returns false. Preserve that refusal before validation, UI work,
            // logging, or a second completion callback.
            if (!__runOriginal)
                return false;

            if (GraveyardKeeperCoop.Multiplayer.LocalHostNativeReadCoordinator
                    .IsConversionOnlyOriginalSaveWriteTarget(slot))
            {
                ReportRefusal("saving", "the selected original slot is protected while its typed conversion is being prepared");
                try { on_complete?.Invoke(null); }
                catch (Exception ex)
                {
                    CoopMod.Logger.LogWarning(
                        "[SaveManifest] Conversion-only save refusal callback: " +
                        ex.GetType().Name);
                }
                return false;
            }

            // The exact native new-game producer may schedule its null-slot
            // allocator before a durable save manifest exists. Its private
            // Attempt-scoped capture owner admits only that exact SaveGame
            // call; it does not authorize a writer, installation, or startup.
            if (NativeCampaignBootstrapCoordinator
                    .IsExactNativeBootstrapPayloadSave(save))
                return true;

            if (CanUseSave(save))
            {
                // A typed campaign's managed slot is written only by typed
                // publication. The managed-slot part, where linked, forks a
                // native save of it into a new co-op slot instead.
                bool forked = false;
                TryForkManagedCampaignSave(slot, save, on_complete, ref forked);
                return !forked;
            }

            ReportRefusal("saving");
            // Save callbacks already use null as the failure signal. Complete
            // them once so mod saving indicators / waiting transfers can unwind;
            // never pass an unchanged slot as though a write had succeeded.
            try { on_complete?.Invoke(null); }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[SaveManifest] Save failure callback: " + ex.Message);
            }
            return false;
        }

        [HarmonyPatch(typeof(PlatformSpecific), "LoadGame")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool BeginLoad_Prefix()
        {
            // The startup checkpoint cleanup and a campaign load are one process
            // lifecycle: a load admits itself before the save store is read, and
            // waits only for an applying cleanup to reach its next safe stop.
            if (!CheckpointLoadAdmission.TryBeginLoad(out string cleanupRefusal))
            {
                ReportRefusal("loading", cleanupRefusal);
                return false;
            }
            if (CanUseNativeSaveType())
                return true;
            ReportRefusal("loading");
            // Vanilla OnLoadSlot dereferences its loaded-save argument and the
            // new-game callback begins installing immediately. Neither has a
            // failure result: do not invoke either callback with null or claim
            // success. End their loading UI explicitly instead.
            return false;
        }

        [HarmonyPatch(typeof(GameSave), "CreateNewSave")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool CreateNewSave_Prefix(bool __runOriginal = true)
        {
            if (!__runOriginal)
                return false;
            if (GraveyardKeeperCoop.Multiplayer.NativeCampaignBootstrapCoordinator
                    .IsCurrentCreateNewSavePermit())
            {
                // The permit exempts this pre-construction bootstrap boundary
                // from native save-field admission, but it still enters the
                // one-way load side before startup cleanup can mutate the catalog.
                if (!CheckpointLoadAdmission.TryBeginLoad(out string cleanupRefusal))
                {
                    ReportRefusal("loading", cleanupRefusal);
                    return false;
                }
                return true;
            }
            return BeginLoad_Prefix();
        }

        [HarmonyPatch(typeof(GameSave), "PrepareForSave")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void NativeInstanceBoundary_Prefix(GameSave __instance)
        {
            if (!CanUseSave(__instance))
            {
                ReportRefusal("capturing or installing native save state");
                throw new InvalidDataException("Online save boundary refused unclassified GameSave fields.");
            }
        }

        [HarmonyPatch(typeof(GameSave), "PrepareAfterLoad")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void PrepareAfterLoad_Prefix(GameSave __instance) => NativeInstanceBoundary_Prefix(__instance);

        [HarmonyPatch(typeof(GameSave), "ToBinary")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void ToBinary_Prefix(GameSave __instance) => NativeInstanceBoundary_Prefix(__instance);

        [HarmonyPatch(typeof(GameSave), "ToJSON")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void ToJSON_Prefix(GameSave __instance) => NativeInstanceBoundary_Prefix(__instance);

        [HarmonyPatch(typeof(GameSave), "QuickSave")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void QuickSave_Prefix(GameSave __instance) => NativeInstanceBoundary_Prefix(__instance);

        [HarmonyPatch(typeof(GameSave), "FromJSON")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static void FromJSON_Prefix(string __0)
        {
            if (!CanUseNativeSaveType())
                throw new InvalidDataException("Online save decoder refused unclassified GameSave fields.");
            if (IsOnlineBoundary() && !NativeSaveDecodePermit.TryConsume(__0, out _))
                throw new InvalidDataException(
                    "Online JSON save decoder requires an exact admitted native ingress permit.");
        }

        [HarmonyPatch(typeof(GameSave), "FromBinary")]
        [HarmonyPostfix]
        public static void NativeDecode_Postfix(GameSave __result)
        {
            if (IsOnlineBoundary() && __result != null && !CanUseSave(__result))
                throw new InvalidDataException("Online save decoder refused unclassified or malformed nested campaign state.");
        }

        [HarmonyPatch(typeof(GameSave), "FromJSON")]
        [HarmonyPostfix]
        public static void FromJSON_Postfix(GameSave __result) => NativeDecode_Postfix(__result);

        [HarmonyPatch(typeof(MainGame), "OnGameLoaded")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool OnGameLoaded_Prefix(GameSave save_data)
        {
            if (CanUseSave(save_data))
                return true;
            ReportRefusal("installing the loaded campaign");
            // Skipping only this callback lets its outer load continuation
            // announce success or start gameplay with the previous campaign.
            throw new InvalidDataException("Online campaign installation refused unclassified or malformed save/map state.");
        }

        [HarmonyPatch(typeof(SaveSlotsMenuGUI), "StartPlayingGame")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool StartPlayingGame_Prefix() => OnGameLoaded_Prefix(MainGame.me?.save);

        internal static void ReportRefusal(string operation, string detail = null)
        {
            const string defaultMessage = "Online save operation stopped: this game's save fields are not fully classified by the mod. No save was installed or written.";
            string message = string.IsNullOrEmpty(detail)
                ? defaultMessage
                : "Online save operation stopped: " + detail +
                  ". Try again in a moment.";
            CoopMod.Logger.LogError("[SaveManifest] Refused " + operation + ": " +
                (string.IsNullOrEmpty(detail) ? "unclassified native save fields" : detail));
            try
            {
                LoadingGUI.HideImmediate();
                LoadingGUI.ShowBlackBackground(false, false);
                GUIElements.me?.ShowSavingStatus(false);
                Utils.ChatManager.AddMessage("[System] " + message);
            }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[SaveManifest] Could not display refusal: " + ex.Message);
            }
        }
    }
}
