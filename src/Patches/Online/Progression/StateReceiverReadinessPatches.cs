using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch(typeof(MainGame), nameof(MainGame.OnGameStartedPlaying))]
    internal static class StateReceiverReadinessPatches
    {
        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(MainGame __instance)
        {
            // Vanilla reaches this point before its owned 0.1 second startup
            // callback runs LateSaveFixer and GlobalEventsCheck. Keep the
            // network state baseline gate closed until that same captured
            // startup receipt proves the full native tail returned.
            bool hasStartupFrame = NativeStartupRuntimeCoordinator.HasActiveFrame;
            if (hasStartupFrame)
            {
                // A stale frame is still the owner of this postfix. Do not
                // fall through to the ambient receiver, which could capture
                // a replacement save/player on the same MainGame instance.
                if (!NativeStartupRuntimeCoordinator.TryGetCurrent(
                        out JoinerProfileManager profiles, out object receipt, out _))
                    return;
                if (profiles.IsTypedNativeStartupReceipt(receipt))
                    return;
            }
            try { OnlineCoopManager.Instance?.NotifyNativeStateInitialized(__instance); }
            catch (Exception ex)
            {
                CoopMod.Logger.LogWarning("[StateReadiness] Could not capture native initialization: " + ex.Message);
            }
        }
    }
}
