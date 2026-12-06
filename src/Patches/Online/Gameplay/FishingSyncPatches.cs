using System;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class FishingSyncPatches
    {
        // Admitted UpdateTakingOut invocations currently on the stack. Only the
        // outermost one reports, so a nested call cannot publish the same catch
        // twice, and the finalizer is what keeps that depth exception-safe.
        private static int updateTakingOutDepth;

        /// <summary>
        /// One admitted <c>FishingGUI.UpdateTakingOut</c> invocation's save
        /// counters. The counts belong to the call that captured them, so a
        /// reentrant update cannot replace another call's baseline, and a prefix
        /// that refuses leaves no baseline for the postfix to compare against.
        /// </summary>
        internal sealed class FishingCatchBaseline
        {
            internal readonly GameSave Save;
            internal readonly int KnownFishes, KnownFishesClear;
            internal readonly bool Outermost;

            internal FishingCatchBaseline(GameSave save, bool outermost)
            {
                Save = save;
                Outermost = outermost;
                KnownFishes = save.known_fishes?.Count ?? 0;
                KnownFishesClear = save.known_fishes_clear?.Count ?? 0;
            }
        }

        [HarmonyPatch(typeof(FishingGUI), "UpdateTakingOut")]
        [HarmonyPrefix]
        internal static void UpdateTakingOut_Prefix(out FishingCatchBaseline __state)
        {
            __state = null;
            if (!IsSyncEnabled()) return;
            GameSave save = MainGame.me?.save;
            if (save == null) return;
            updateTakingOutDepth++;
            __state = new FishingCatchBaseline(save, updateTakingOutDepth == 1);
        }

        [HarmonyPatch(typeof(FishingGUI), "UpdateTakingOut")]
        [HarmonyPostfix]
        internal static void UpdateTakingOut_Postfix(FishingCatchBaseline __state)
        {
            // A refused prefix captured no baseline, and only the outermost
            // admitted call reports the whole top-level change.
            if (__state == null || !__state.Outermost || !IsSyncEnabled()) return;
            GameSave save = __state.Save;
            if (!ReferenceEquals(MainGame.me?.save, save)) return;

            int knownCountAfter = save.known_fishes?.Count ?? 0;
            int clearCountAfter = save.known_fishes_clear?.Count ?? 0;
            bool knownFishesGrew = knownCountAfter > __state.KnownFishes;
            bool clearFishesGrew = clearCountAfter > __state.KnownFishesClear;
            if (!knownFishesGrew && !clearFishesGrew) return;

            FishingSync sync = FishingSync.Instance;
            if (sync == null) return;

            if (clearFishesGrew && clearCountAfter > 0)
            {
                string newClearName = save.known_fishes_clear[clearCountAfter - 1];
                string newFishId = knownFishesGrew && knownCountAfter > 0
                    ? save.known_fishes[knownCountAfter - 1]
                    : string.Empty;
                sync.SendFishCaught(newFishId, newClearName);
            }
            else if (knownFishesGrew && knownCountAfter > 0)
            {
                sync.SendFishCaught(save.known_fishes[knownCountAfter - 1], string.Empty);
            }

            sync.MarkDirty();
        }

        [HarmonyPatch(typeof(FishingGUI), "UpdateTakingOut")]
        [HarmonyFinalizer]
        internal static Exception UpdateTakingOut_Finalizer(Exception __exception,
            FishingCatchBaseline __state)
        {
            // Runs on the success, skipped and thrown paths, so the depth returns
            // to its prior value even when the original throws.
            if (__state != null && updateTakingOutDepth > 0) updateTakingOutDepth--;
            return __exception;
        }

        [HarmonyPatch(typeof(FishingGUI), "SaveLastBait")]
        [HarmonyPostfix]
        internal static void SaveLastBait_Postfix()
        {
            if (!IsSyncEnabled()) return;
            FishingSync sync = FishingSync.Instance;
            if (sync == null) return;
            sync.MarkDirty();
        }

        private static bool IsSyncEnabled()
        {
            OnlineCoopManager onlineCoop = OnlineCoopManager.Instance;
            return onlineCoop != null && onlineCoop.IsOnlineCoopEnabled;
        }
    }
}
