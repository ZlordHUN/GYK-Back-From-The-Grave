using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using NodeCanvas.Tasks.Actions;
using NodeCanvas.Tasks.Conditions;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    internal static class MobTargetingAdapter
    {
        private static readonly PropertyInfo OwnerAgent =
            AccessTools.Property(typeof(WGOBehaviourAction), "ownerAgent");
        private static readonly PropertyInfo ConditionOwnerAgent =
            AccessTools.Property(typeof(WGOBehaviourCondition), "ownerAgent");

        internal static WorldGameObject GetMob(object task)
        {
            PropertyInfo property = task is WGOBehaviourCondition ? ConditionOwnerAgent : OwnerAgent;
            Component owner = property?.GetValue(task, null) as Component;
            WorldGameObject mob = owner?.GetComponent<WorldObjectPart>()?.parent;
            return CombatSync.IsTargetableMob(mob) ? mob : null;
        }

        internal static WorldGameObject Resolve(object task) =>
            CombatSync.Instance?.ResolveMobTarget(GetMob(task));

        internal static bool RequiresTarget(object task) =>
            CombatSync.IsMobTargetingActive && GetMob(task) != null;

        internal static WorldGameObject SelectAttackTarget(WorldGameObject vanilla, WGOBehaviourAction task) =>
            Resolve(task) ?? vanilla;
    }

    // Null is an intentional "no authenticated live target", not permission to
    // attack the ambient local player. Keep target-dependent native tasks idle
    // until a valid target arrives, while leaving non-mob quest/NPC tasks alone.
    [HarmonyPatch]
    internal static class MobTargetRequiredActionPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (Type type in new[] { typeof(Action_PerformAttack), typeof(Action_ThrowProjectile),
                typeof(Action_ThrowProjectilesAround), typeof(Action_AnimateAndMove),
                typeof(Action_FollowPlayer), typeof(Action_LookAtPlayer) })
                yield return AccessTools.Method(type, "OnExecute");
            yield return AccessTools.Method(typeof(Action_EscapePlayer), "OnUpdate");
        }
        [HarmonyPrefix]
        private static bool Prefix(WGOBehaviourAction __instance)
        {
            if (!MobTargetingAdapter.RequiresTarget(__instance) || MobTargetingAdapter.Resolve(__instance) != null)
                return true;
            __instance.EndAction(false);
            return false;
        }
    }

    [HarmonyPatch]
    internal static class MobTargetRequiredConditionPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Condition_PlayerInRange), "OnCheck");
            yield return AccessTools.Method(typeof(Condition_PlayerInSpawnerRange), "OnCheck");
            yield return AccessTools.Method(typeof(Condition_AnchorInRangePlayer), "OnCheck");
        }
        [HarmonyPrefix]
        private static bool Prefix(WGOBehaviourCondition __instance, ref bool __result)
        {
            if (!MobTargetingAdapter.RequiresTarget(__instance) || MobTargetingAdapter.Resolve(__instance) != null)
                return true;
            __result = false;
            return false;
        }
    }

    internal static class MobFollowTargetAdapter
    {
        private sealed class Follow
        {
            internal Action_FollowPlayer Task;
            internal WorldGameObject Mob;
            internal Transform Target;
            internal object Session;
        }
        private static readonly ConditionalWeakTable<MovementComponent, Follow> active =
            new ConditionalWeakTable<MovementComponent, Follow>();
        private static readonly FieldInfo Target = AccessTools.Field(typeof(MovementComponent), "target");
        private static readonly FieldInfo PathDelay = AccessTools.Field(typeof(MovementComponent), "follow_pathfinding_delay");
        private static readonly FieldInfo WallsDelay = AccessTools.Field(typeof(MovementComponent), "walls_check_delay");

        internal static void Capture(Action_FollowPlayer task)
        {
            WorldGameObject mob = MobTargetingAdapter.GetMob(task);
            MovementComponent movement = mob?.components?.character;
            if (!CombatSync.IsMobTargetingActive || movement == null || !task.isRunning ||
                movement.movement_state != MovementComponent.MovementState.Following) return;
            object session = CombatSync.Instance.CaptureMobFollowBinding();
            if (session == null) return;
            active.Remove(movement);
            active.Add(movement, new Follow { Task = task, Mob = mob, Target = movement.following_target, Session = session });
        }

        internal static bool BeforeUpdate(MovementComponent movement)
        {
            if (!active.TryGetValue(movement, out Follow follow)) return true;
            if (!follow.Task.isRunning ||
                !ReferenceEquals(movement.following_target, follow.Target) ||
                !ReferenceEquals(MobTargetingAdapter.GetMob(follow.Task), follow.Mob))
            {
                active.Remove(movement);
                return true;
            }
            WorldGameObject selected = CombatSync.Instance?.IsCurrentMobFollowBinding(follow.Session) == true
                ? CombatSync.Instance.ResolveMobTarget(follow.Mob) : null;
            if (selected == null)
            {
                active.Remove(movement);
                movement.StopTargetFollowing();
                follow.Task.EndAction(false);
                return false;
            }
            if (!ReferenceEquals(selected.transform, follow.Target))
            {
                // Retarget only this still-running mob Follow task. Preserve the
                // native completion callback/minimum distance and invalidate its
                // old path delays; never restart arbitrary scripted movement.
                Target.SetValue(movement, selected.transform);
                PathDelay.SetValue(movement, 0f);
                WallsDelay.SetValue(movement, 0f);
                follow.Target = selected.transform;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Action_FollowPlayer), "OnExecute")]
    internal static class MobFollowCapturePatch
    {
        [HarmonyPostfix]
        private static void Postfix(Action_FollowPlayer __instance) => MobFollowTargetAdapter.Capture(__instance);
    }

    [HarmonyPatch(typeof(MovementComponent), "UpdateFollowing")]
    internal static class MobFollowRefreshPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(MovementComponent __instance) => MobFollowTargetAdapter.BeforeUpdate(__instance);
    }

    [HarmonyPatch(typeof(WGOBehaviourAction), "player_wgo", MethodType.Getter)]
    internal static class MobActionTargetPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(WGOBehaviourAction __instance, ref WorldGameObject __result)
        {
            WorldGameObject selected = MobTargetingAdapter.Resolve(__instance);
            if (selected == null) return true;
            __result = selected;
            return false;
        }
    }

    [HarmonyPatch(typeof(WGOBehaviourCondition), "player_wgo", MethodType.Getter)]
    internal static class MobConditionTargetPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(WGOBehaviourCondition __instance, ref WorldGameObject __result)
        {
            WorldGameObject selected = MobTargetingAdapter.Resolve(__instance);
            if (selected == null) return true;
            __result = selected;
            return false;
        }
    }

    // These native attack tasks bypass the shared player_wgo getters. Replace
    // only their player reads, retaining native callbacks/timing/attack types.
    // Do not swap MainGame.player or touch player attacks or NPC quest graphs.
    [HarmonyPatch]
    internal static class MobAttackTargetPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Action_PerformAttack), "OnExecute");
            yield return AccessTools.Method(typeof(Action_ThrowProjectile), "OnExecute");
            yield return AccessTools.Method(typeof(Action_ThrowProjectilesAround), "OnExecute");
            yield return AccessTools.Method(typeof(Action_AnimateAndMove), "OnExecute");
        }

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            FieldInfo player = AccessTools.Field(typeof(MainGame), "player");
            MethodInfo choose = AccessTools.Method(typeof(MobTargetingAdapter), "SelectAttackTarget");
            foreach (CodeInstruction instruction in instructions)
            {
                yield return instruction;
                if (instruction.opcode != OpCodes.Ldfld || !Equals(instruction.operand, player)) continue;
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Call, choose);
            }
        }
    }

    // Keep each owner's existing native damage/armor/invulnerability pipeline.
    // A proxy or a client without current host mob provenance may not be hurt.
    // An enemy's hit on a remote occupant's avatar, on a floor this machine holds, is carried to that
    // occupant (d-floor2b6). The native write on the avatar stays refused, as it is for every avatar.
    [HarmonyPatch(typeof(CombatComponent), "WasHitBy")]
    internal static class MobOwnerDamagePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(CombatComponent __instance, CombatComponent other, ObjectDefinition.DamageType damage_type)
        {
            CombatSync.Instance?.CarryFloorEnemyHit(__instance?.wgo, other?.wgo, damage_type);
            return CombatSync.MayReceiveNativeMobDamage(__instance?.wgo, other?.wgo);
        }
    }

    // Catch-all for a held joining keeper. Hits and projectiles are skipped above; a
    // flow node's DecHP, a hazard or a script's negative hp reach the keeper through
    // the native invulnerability question every player HP loss already asks (DecHP and
    // AddToParams), so answering yes while the hold shows covers them without a save
    // parameter and without touching any other keeper.
    [HarmonyPatch(typeof(WorldGameObject), "IsPlayerInvulnerable")]
    internal static class JoinHoldInvulnerabilityPatch
    {
        [HarmonyPostfix]
        private static void Postfix(WorldGameObject __instance, ref bool __result)
        {
            if (!__result && JoinHoldProtection.IsLocalKeeperHeld(__instance)) __result = true;
        }
    }

    [HarmonyPatch(typeof(ProjectileObject), "Create")]
    internal static class MobProjectileCapturePatch
    {
        [HarmonyPostfix]
        private static void Postfix(ProjectileObject __result, WorldGameObject father) =>
            CombatSync.CaptureMobProjectile(__result, father);
    }

    [HarmonyPatch(typeof(ProjectileObject), "OnHitCombat")]
    internal static class MobProjectileOwnerDamagePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(ProjectileObject __instance, CombatComponent combat)
        {
            // An enemy projectile's hit on a remote occupant's avatar is carried to that occupant (d-floor2b6).
            CombatSync.Instance?.CarryFloorEnemyProjectileHit(__instance, combat?.wgo);
            return CombatSync.MayReceiveNativeMobProjectileDamage(combat?.wgo, __instance);
        }
    }

    [HarmonyPatch(typeof(ProjectileObject), "OnHitNonCombat")]
    internal static class MobProjectileNonCombatDamagePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(ProjectileObject __instance, WorldGameObject wgo)
        {
            CombatSync.Instance?.CarryFloorEnemyProjectileHit(__instance, wgo);
            return CombatSync.MayReceiveNativeMobProjectileDamage(wgo, __instance);
        }
    }
}
