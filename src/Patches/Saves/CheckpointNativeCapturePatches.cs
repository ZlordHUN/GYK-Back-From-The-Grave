using System;
using HarmonyLib;
using GraveyardKeeperCoop.Features;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Excludes ordinary native save entry while a host checkpoint owns the
    /// serializer lease. Checkpoint calls pass only through their one-shot
    /// stage/save/slot/thread permit.
    /// </summary>
    [HarmonyPatch]
    internal static class CheckpointNativeCapturePatches
    {
        private static bool TryEnter(
            CheckpointNativeCaptureGate.NativeStage stage,
            object slot,
            object save,
            out CheckpointNativeCaptureGate.NativeInvocationScope state)
        {
            return CheckpointNativeCaptureGate.TryEnterNativeCall(
                stage, slot, save, out state, out _);
        }

        private static void FailTrackedTicket(SaveSlotData slot, string reason)
        {
            if (ManualSaveNativeWriteCoordinator.TryGetTicket(
                    slot, out ManualSaveNativeWriteCoordinator.Ticket ticket))
                ticket.Fail(reason);
        }

        private static bool RefuseCallbackSave(SaveSlotData slot,
            PlatformSpecific.OnSaveCompleteDelegate callback, string reason)
        {
            FailTrackedTicket(slot, reason);
            callback?.Invoke(null);
            return false;
        }

        [HarmonyPatch(typeof(PlatformSpecific), "SaveGame")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First + 1)]
        internal static bool SaveGame_Prefix(
            object[] __args,
            out CheckpointNativeCaptureGate.NativeInvocationScope __state,
            bool __runOriginal = true)
        {
            __state = null;
            if (!__runOriginal) return false;
            SaveSlotData slot = __args != null && __args.Length > 0
                ? __args[0] as SaveSlotData : null;
            GameSave save = __args != null && __args.Length > 1
                ? __args[1] as GameSave : null;
            PlatformSpecific.OnSaveCompleteDelegate callback =
                __args != null && __args.Length > 2
                    ? __args[2] as PlatformSpecific.OnSaveCompleteDelegate : null;

            if (TryEnter(CheckpointNativeCaptureGate.NativeStage.PlatformSaveGame,
                    slot, save, out __state))
                return true;

            return RefuseCallbackSave(slot, callback,
                "The public native save was refused while checkpoint capture held the serializer.");
        }

        [HarmonyPatch(typeof(PlatformSpecific), "SaveGame")]
        [HarmonyFinalizer]
        internal static Exception SaveGame_Finalizer(Exception __exception,
            CheckpointNativeCaptureGate.NativeInvocationScope __state)
        {
            __state?.Dispose();
            return __exception;
        }

        [HarmonyPatch(typeof(PlatformSpecific), "SaveSlotInfoAndData")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First + 1)]
        internal static bool SaveSlotInfoAndData_Prefix(
            object[] __args,
            out CheckpointNativeCaptureGate.NativeInvocationScope __state,
            bool __runOriginal = true)
        {
            __state = null;
            if (!__runOriginal) return false;
            SaveSlotData slot = __args != null && __args.Length > 0
                ? __args[0] as SaveSlotData : null;
            GameSave save = __args != null && __args.Length > 1
                ? __args[1] as GameSave : null;
            PlatformSpecific.OnSaveCompleteDelegate callback =
                __args != null && __args.Length > 2
                    ? __args[2] as PlatformSpecific.OnSaveCompleteDelegate : null;

            if (TryEnter(CheckpointNativeCaptureGate.NativeStage.PlatformSaveSlotInfoAndData,
                    slot, save, out __state))
                return true;

            return RefuseCallbackSave(slot, callback,
                "The delayed native slot writer was refused while checkpoint capture held the serializer.");
        }

        [HarmonyPatch(typeof(PlatformSpecific), "SaveSlotInfoAndData")]
        [HarmonyFinalizer]
        internal static Exception SaveSlotInfoAndData_Finalizer(Exception __exception,
            CheckpointNativeCaptureGate.NativeInvocationScope __state)
        {
            __state?.Dispose();
            return __exception;
        }

        [HarmonyPatch(typeof(PlatformSpecific), "SaveGameDataToSlot")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First + 1)]
        internal static bool SaveGameDataToSlot_Prefix(
            object[] __args,
            out CheckpointNativeCaptureGate.NativeInvocationScope __state)
        {
            SaveSlotData slot = __args != null && __args.Length > 0
                ? __args[0] as SaveSlotData : null;
            GameSave save = __args != null && __args.Length > 1
                ? __args[1] as GameSave : null;

            if (TryEnter(CheckpointNativeCaptureGate.NativeStage.PlatformSaveGameDataToSlot,
                    slot, save, out __state))
                return true;

            FailTrackedTicket(slot,
                "The native data writer was refused while checkpoint capture held the serializer.");
            throw new InvalidOperationException(
                "The native data writer was refused while checkpoint capture held the serializer.");
        }

        [HarmonyPatch(typeof(PlatformSpecific), "SaveGameDataToSlot")]
        [HarmonyFinalizer]
        internal static Exception SaveGameDataToSlot_Finalizer(Exception __exception,
            CheckpointNativeCaptureGate.NativeInvocationScope __state)
        {
            __state?.Dispose();
            return __exception;
        }

        [HarmonyPatch(typeof(SaveSlotData), "PrepareForSave")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First + 1)]
        internal static void SlotPrepareForSave_Prefix(SaveSlotData __instance,
            out CheckpointNativeCaptureGate.NativeInvocationScope __state)
        {
            object save = __instance?.linked_save;
            if (TryEnter(CheckpointNativeCaptureGate.NativeStage.SlotPrepareForSave,
                    __instance, save, out __state))
                return;
            throw new InvalidOperationException(
                "Native slot preparation was refused while checkpoint capture held the serializer.");
        }

        [HarmonyPatch(typeof(SaveSlotData), "PrepareForSave")]
        [HarmonyFinalizer]
        internal static Exception SlotPrepareForSave_Finalizer(Exception __exception,
            CheckpointNativeCaptureGate.NativeInvocationScope __state)
        {
            __state?.Dispose();
            return __exception;
        }

        [HarmonyPatch(typeof(SaveSlotData), "ToJSON")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First + 1)]
        internal static void SlotToJson_Prefix(SaveSlotData __instance,
            out CheckpointNativeCaptureGate.NativeInvocationScope __state)
        {
            object save = __instance?.linked_save;
            if (TryEnter(CheckpointNativeCaptureGate.NativeStage.SlotToJson,
                    __instance, save, out __state))
                return;
            throw new InvalidOperationException(
                "Native slot metadata serialization was refused while checkpoint capture held the serializer.");
        }

        [HarmonyPatch(typeof(SaveSlotData), "ToJSON")]
        [HarmonyFinalizer]
        internal static Exception SlotToJson_Finalizer(Exception __exception,
            CheckpointNativeCaptureGate.NativeInvocationScope __state)
        {
            __state?.Dispose();
            return __exception;
        }

        [HarmonyPatch(typeof(GameSave), "PrepareForSave")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First + 1)]
        internal static void GameSavePrepareForSave_Prefix(GameSave __instance,
            out CheckpointNativeCaptureGate.NativeInvocationScope __state)
        {
            if (TryEnter(CheckpointNativeCaptureGate.NativeStage.GameSavePrepareForSave,
                    null, __instance, out __state))
                return;
            throw new InvalidOperationException(
                "Native campaign preparation was refused while checkpoint capture held the serializer.");
        }

        [HarmonyPatch(typeof(GameSave), "PrepareForSave")]
        [HarmonyFinalizer]
        internal static Exception GameSavePrepareForSave_Finalizer(Exception __exception,
            CheckpointNativeCaptureGate.NativeInvocationScope __state)
        {
            __state?.Dispose();
            return __exception;
        }

        [HarmonyPatch(typeof(GameSave), "ToBinary")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First + 1)]
        internal static void GameSaveToBinary_Prefix(GameSave __instance,
            out CheckpointNativeCaptureGate.NativeInvocationScope __state)
        {
            if (TryEnter(CheckpointNativeCaptureGate.NativeStage.GameSaveToBinary,
                    null, __instance, out __state))
                return;
            throw new InvalidOperationException(
                "Native campaign serialization was refused while checkpoint capture held the serializer.");
        }

        [HarmonyPatch(typeof(GameSave), "ToBinary")]
        [HarmonyFinalizer]
        internal static Exception GameSaveToBinary_Finalizer(Exception __exception,
            CheckpointNativeCaptureGate.NativeInvocationScope __state)
        {
            __state?.Dispose();
            return __exception;
        }
    }
}
