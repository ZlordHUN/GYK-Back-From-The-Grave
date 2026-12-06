using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    // HitOther must return false before collision receipts/SuccessAttack. The
    // WasHitBy guard also covers direct native callers, before GetDamage executes.
    [HarmonyPatch(typeof(CombatComponent), "HitOther")]
    internal static class PlayerAttackEmissionPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(CombatComponent __instance, CombatComponent other_combat_component, ref bool __result)
        {
            if (PlayerAttackAuthority.MayHit(__instance?.wgo, other_combat_component?.wgo)) return true;
            __result = false;
            return false;
        }
    }

    [HarmonyPatch(typeof(CombatComponent), "WasHitBy")]
    internal static class PlayerAttackReceptionPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(CombatComponent __instance, CombatComponent other) =>
            PlayerAttackAuthority.MayHit(other?.wgo, __instance?.wgo);
    }

    [HarmonyPatch(typeof(ProjectileObject), "Create")]
    internal static class PlayerProjectileEmissionPatch
    {
        [HarmonyPostfix]
        private static void Postfix(ProjectileObject __result, WorldGameObject father) =>
            PlayerAttackAuthority.Capture(__result, father);
    }

    [HarmonyPatch(typeof(ProjectileObject), "OnHitCombat")]
    internal static class PlayerProjectileCombatPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(ProjectileObject __instance, CombatComponent combat) =>
            PlayerAttackAuthority.MayHit(__instance, combat?.wgo);
    }

    [HarmonyPatch(typeof(ProjectileObject), "OnHitNonCombat")]
    internal static class PlayerProjectileWorldPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(ProjectileObject __instance, WorldGameObject wgo) =>
            PlayerAttackAuthority.MayHitWorld(__instance, wgo);
    }
}
