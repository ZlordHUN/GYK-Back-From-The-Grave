using GraveyardKeeperCoop.Features;
using HarmonyLib;
using System;
using System.Globalization;
using System.IO;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Patches PlatformSpecific.GetNewSlotFilename to prefix multiplayer saves with "coop_".
    /// This ensures that saves created during a multiplayer session are tagged so they
    /// can be filtered out of single-player save lists and only shown in multiplayer mode.
    ///
    /// The selected ID is claimed with the same persistent marker as every other
    /// co-op slot allocator, so two running games cannot choose the same coop_N.
    /// Every existing entry naming a slot occupies it, so a new save never inherits
    /// an earlier one's payload, backup, sidecar or marker. The direct co-op path
    /// offers the claim's receipt to the native writer entry that follows, so that
    /// writer is bound to this allocation instead of inheriting the name by
    /// convention (the owned native-bootstrap path never reaches a native writer).
    /// </summary>
    [HarmonyPatch(typeof(PlatformSpecific), "GetNewSlotFilename")]
    public class GetNewSlotFilenamePatches
    {
        private const string CoopSlotNamespace = ExclusiveSaveSlotClaim.CoopSlotNamespace;
        private const int MaximumCoopSlotNumber = ExclusiveSaveSlotClaim.MaximumCoopSlotNumber;

        static bool Prefix(ref string __result)
        {
            if (GraveyardKeeperCoop.Multiplayer.NativeCampaignBootstrapCoordinator
                    .TryBeginNativeBootstrapFilenameSelection(out var bootstrapScope))
                return PrefixOwnedNativeBootstrap(ref __result, bootstrapScope);

            bool multiplayerSaveMode = MainMenuPatches.IsMultiplayerSaveMode;
            bool multiplayerSaveContext = MainMenuPatches.IsMultiplayerSaveContextActive();
            if (!multiplayerSaveMode && !multiplayerSaveContext)
                return true;

            try
            {
                string saveFolder = PlatformSpecific.GetSaveFolder();
                // The native folder lookup can reenter menu/session callbacks.
                // Once this call was admitted as a co-op save, context drift
                // must fail the allocation. Returning to the native allocator
                // would produce a numeric filename for a stale co-op attempt.
                if (MainMenuPatches.IsMultiplayerSaveMode != multiplayerSaveMode ||
                    MainMenuPatches.IsMultiplayerSaveContextActive() != multiplayerSaveContext)
                {
                    CoopMod.Logger.LogWarning(
                        "[GetNewSlotFilename] Refused co-op filename allocation after save-context drift");
                    __result = null;
                    return false;
                }
                string currentFolder = PlatformSpecific.GetSaveFolder();
                if (!string.Equals(saveFolder, currentFolder, StringComparison.Ordinal) ||
                    MainMenuPatches.IsMultiplayerSaveMode != multiplayerSaveMode ||
                    MainMenuPatches.IsMultiplayerSaveContextActive() != multiplayerSaveContext)
                {
                    CoopMod.Logger.LogWarning(
                        "[GetNewSlotFilename] Refused co-op filename allocation after save-folder or context drift");
                    __result = null;
                    return false;
                }
                saveFolder = currentFolder;
                if (string.IsNullOrEmpty(saveFolder))
                {
                    CoopMod.Logger.LogError(
                        "[GetNewSlotFilename] The native save folder is unavailable");
                    __result = null;
                    return false;
                }

                Directory.CreateDirectory(saveFolder);
                if (!ExclusiveSaveSlotClaim.TryClaimFirstFree(saveFolder,
                        CoopSlotNamespace, MaximumCoopSlotNumber,
                        out int number, out ExclusiveSaveSlotClaim.Receipt claim,
                        out string claimError))
                {
                    CoopMod.Logger.LogError(
                        "[GetNewSlotFilename] Could not find an available coop_ slot filename: " +
                        claimError);
                    __result = null;
                    return false;
                }

                string filename = CoopSlotNamespace + number.ToString(
                    CultureInfo.InvariantCulture);
                CoopMod.Logger.LogInfo(
                    $"[GetNewSlotFilename] Multiplayer mode: assigned filename {filename}");
                // The game receives only the name. The receipt that proves this
                // attempt's claim is offered to the one native slot writer that
                // follows on this call stack, which proves it again at its data
                // stage and its completion. That entry takes the offer whether or
                // not it uses it, so a later writer of the same name never
                // inherits it.
                ExclusiveSaveSlotClaim.PublishAllocation(saveFolder,
                    CoopSlotNamespace, number, claim, multiplayerSaveMode,
                    multiplayerSaveContext);
                __result = filename;
                return false;
            }
            catch (Exception exception)
            {
                CoopMod.Logger.LogError(
                    "[GetNewSlotFilename] The co-op slot claim failed: " +
                    exception.GetType().Name);
                __result = null;
                return false;
            }
        }

        private static bool PrefixOwnedNativeBootstrap(ref string __result,
            GraveyardKeeperCoop.Multiplayer.NativeCampaignBootstrapCoordinator
                .NativePayloadFilenameCallScope scope)
        {
            if (scope == null)
                throw new InvalidOperationException(
                    "The owned native filename prefix did not receive its exact callback scope.");

            using (scope)
            {
                bool multiplayerSaveMode = MainMenuPatches.IsMultiplayerSaveMode;
                scope.RequireCurrent(scope.ExpectedFolder,
                    "the multiplayer save-mode read");
                if (!multiplayerSaveMode)
                {
                    bool multiplayerContext = MainMenuPatches.IsMultiplayerSaveContextActive();
                    scope.RequireCurrent(scope.ExpectedFolder,
                        "the multiplayer save-context read");
                    if (!multiplayerContext)
                        scope.Abort("the owned native filename callback lost its multiplayer save context");
                }

                string saveFolder = PlatformSpecific.GetSaveFolder();
                scope.RequireCurrent(saveFolder, "native save-folder lookup");
                try
                {
                    Directory.CreateDirectory(saveFolder);
                }
                catch (Exception exception)
                {
                    __result = null;
                    CoopMod.Logger.LogError(
                        "[GetNewSlotFilename] The native save folder could not be prepared: " +
                        exception.GetType().Name);
                    scope.Abort(
                        "the exact native bootstrap allocator could not prepare its save folder: " +
                        exception.GetType().Name);
                    return false;
                }
                scope.RequireCurrent(saveFolder, "native save-folder preparation");
                if (!ExclusiveSaveSlotClaim.TryClaimFirstFree(saveFolder,
                        CoopSlotNamespace, MaximumCoopSlotNumber,
                        out int number, out _, out string claimError))
                {
                    __result = null;
                    CoopMod.Logger.LogError(
                        "[GetNewSlotFilename] Could not find an available coop_ slot filename: " +
                        claimError);
                    scope.Abort(
                        "the exact native bootstrap allocator found no available coop_ filename: " +
                        claimError);
                    return false;
                }

                // The claim is a file effect like the former existence checks:
                // the owner must still be current before its name is accepted.
                scope.RequireCurrent(saveFolder, "native save-slot claim");
                string filename = CoopSlotNamespace + number.ToString(
                    CultureInfo.InvariantCulture);
                CoopMod.Logger.LogInfo(
                    $"[GetNewSlotFilename] Multiplayer mode: assigned filename {filename}");
                scope.RequireCurrent(saveFolder,
                    "native filename assignment logging");
                scope.Complete(filename);
                __result = filename;
                return false;
            }
        }
    }
}
