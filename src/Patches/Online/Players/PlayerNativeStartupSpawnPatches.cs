using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Binds the one native local SpawnPlayer transition to the exact startup
    /// receipt and Item. Remote avatar creation and ordinary offline spawning
    /// stay on their existing paths.
    /// </summary>
    [HarmonyPatch(typeof(PlayerComponent), nameof(PlayerComponent.SpawnPlayer))]
    internal static class PlayerNativeStartupSpawnPatches
    {
        private sealed class SpawnState
        {
            internal readonly JoinerProfileManager Owner;
            internal readonly object Receipt;
            internal readonly object Witness;
            internal readonly bool OwnsLocalSpawn;

            internal SpawnState(JoinerProfileManager owner, object receipt,
                object witness, bool ownsLocalSpawn)
            {
                Owner = owner;
                Receipt = receipt;
                Witness = witness;
                OwnsLocalSpawn = ownsLocalSpawn;
            }
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(bool is_local_player, Item inventory,
            ref SpawnState __state)
        {
            if (!NativeStartupRuntimeCoordinator.HasActiveFrame) return true;
            if (!NativeStartupRuntimeCoordinator.TryGetCurrent(
                    out JoinerProfileManager owner, out object receipt, out _))
                return false;
            if (!owner.IsTypedNativeStartupReceipt(receipt))
                return false;
            if (!is_local_player)
                return true;

            if (!owner.TryBeginNativeStartupSpawn(receipt, is_local_player,
                    inventory, out object witness))
            {
                owner.RetireNativeStartupReceipt(receipt);
                CoopMod.Logger.LogError(
                    "[NativeStartup] Refused a local SpawnPlayer call outside its exact selected Item and active typed world.");
                return false;
            }
            __state = new SpawnState(owner, receipt, witness, true);
            return true;
        }

        [HarmonyPostfix]
        [HarmonyPriority(Priority.First)]
        private static void Postfix(bool is_local_player, Item inventory,
            PlayerComponent __result, SpawnState __state)
        {
            if (__state == null || !__state.OwnsLocalSpawn) return;
            if (__state.Owner.TryPromoteNativeStartupSpawn(__state.Witness,
                    __result, is_local_player, inventory))
                return;
            __state.Owner.RetireNativeStartupReceipt(__state.Receipt);
            CoopMod.Logger.LogError(
                "[NativeStartup] The native local player did not promote the exact owned SpawnPlayer result.");
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception,
            SpawnState __state)
        {
            if (__exception != null && __state?.Receipt != null)
                __state.Owner?.RetireNativeStartupReceipt(__state.Receipt);
            return __exception;
        }
    }
}
