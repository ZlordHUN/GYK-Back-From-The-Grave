using HarmonyLib;
using System;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Received loads own the native file read so the bytes checked against the
    /// transfer proof are the same bytes decoded before native completion.
    /// Ordinary and unbound local loads remain on the game's implementation.
    /// </summary>
    [HarmonyPatch(typeof(PlatformSpecific), "LoadGame")]
    public static class ReceivedSaveNativeReadPatches
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First + 1)]
        public static bool LoadGame_Prefix(SaveSlotData slot,
            PlatformSpecific.OnGameLoadedDelegate on_lodaded,
            bool __runOriginal)
        {
            // Preserve an earlier Harmony refusal. In particular, a gate that
            // already declined this call retains ownership of its own recovery.
            if (!__runOriginal)
                return true;

            ReceivedSaveLoadCallbackBinding binding =
                ReceivedSaveLoadCallbackBinding.CurrentCallback;
            bool indexedNativeSlot = CheckpointNativeMaterializationStore
                .MustUseMaterializationIndex(slot?.filename_no_extension);
            if (binding == null)
            {
                // The only local online native read admitted here is the
                // synchronous LoadGame call nested in the exact claimed host
                // OnLoadSlot invocation. A pending start token by itself is
                // never decoder authority.
                LocalHostNativeReadClaim currentClaim =
                    LocalHostNativeReadCoordinator.CurrentOnLoadSlotClaim;
                if (currentClaim == null)
                    return !indexedNativeSlot;
                if (indexedNativeSlot && currentClaim.NativeReadReceipt == null)
                    return false;
                if (!LocalHostNativeReadCoordinator.TryConsumeLoadCall(
                        slot, out LocalHostNativeReadClaim localClaim))
                    return false;
                LocalHostNativeReadCoordinator.Begin(
                    localClaim, slot, on_lodaded);
                return false;
            }

            if (indexedNativeSlot)
            {
                if (!binding.IsReceivedTypedMaterializationBinding)
                {
                    binding.FailIfCurrent(
                        "Indexed native checkpoints require the exact received materialization reader.");
                    return false;
                }
            }

            if (!binding.NativeLoadAdmitted)
            {
                binding.FailIfCurrent(
                    "The received campaign load was not admitted by its save menu.");
                return false;
            }

            ReceivedSaveNativeReadCoordinator.Begin(slot, on_lodaded, binding);
            // The coordinator invokes the captured native completion delegate
            // only after the exact proof-matching bytes have been decoded.
            return false;
        }
    }

}
