using System;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    // A world mob's shot is simulated on every game, and each game's copy of it lands on its own copy of a
    // breakable object (a jug, a barrel). The HP write of that hit is the same damage everywhere, so a member
    // keeps it local and only the host's copy counts as shared work (CombatSync.SharedWork.cs). This window
    // marks the one non-combat hit whose write that is. The finalizer closes it however the hit ended.
    [HarmonyPatch(typeof(ProjectileObject), "OnHitNonCombat")]
    internal static class MobProjectileSharedWorkWindowPatch
    {
        [HarmonyPrefix]
        private static void Prefix(ProjectileObject __instance, WorldGameObject wgo, bool __runOriginal)
        {
            // A prefix that skipped the original left nothing to window.
            if (__runOriginal)
                CombatSync.Instance?.BeginMobShotOnSharedObject(__instance, wgo);
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(Exception __exception)
        {
            CombatSync.Instance?.EndMobShotOnSharedObject();
            return __exception;
        }
    }
}
