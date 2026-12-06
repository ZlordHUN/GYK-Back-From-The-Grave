using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using System;
using System.Reflection;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Story and cutscene NPC walks (decisions 84 and 85, slice d-npc2). The GoTo postfix sees a
    /// Flow_GoTo's walk to a GD point; the SetSpeed postfix announces it once Flow_GoTo has set the
    /// speed; the StopMovement prefix sees a walk the runner interrupts, and the OnPathFailed prefix a
    /// walk whose path failed. Each hook returns at once outside an online session.
    /// </summary>
    [HarmonyPatch(
        typeof(MovementComponent),
        nameof(MovementComponent.GoTo),
        new System.Type[]
        {
            typeof(GameObject),
            typeof(bool),
            typeof(GJCommons.VoidDelegate),
            typeof(GJCommons.VoidDelegate),
            typeof(bool),
            typeof(MovementComponent.GoToMethod),
            typeof(string),
            typeof(System.Nullable<uint>),
            typeof(bool),
            typeof(GDPoint)
        })]
    internal static class NpcStoryWalkGoToPatches
    {
        private static readonly FieldInfo NativeCompletionCallbackField =
            typeof(MovementComponent).GetField("on_complete",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        [HarmonyPrefix]
        internal static void Prefix(MovementComponent __instance, bool from_script,
            ref SpawnSync.StoryGuestGoToHandoff __state)
        {
            __state = null;
            if (!from_script || __instance == null || NativeCompletionCallbackField == null) return;
            SpawnSync owner = SpawnSync.Instance;
            if (owner == null) return;
            Delegate previousCompletion = NativeCompletionCallbackField.GetValue(__instance) as Delegate;
            __state = owner.CaptureStoryGuestGoToHandoff(__instance, previousCompletion);
        }

        [HarmonyPostfix]
        internal static void Postfix(MovementComponent __instance, GameObject dest,
            MovementComponent.GoToMethod goto_method, bool from_script, GDPoint target_gdp)
        {
            SpawnSync.Instance?.BeginStoryWalkGoTo(__instance, dest, goto_method, from_script, target_gdp);
        }

        [HarmonyFinalizer]
        internal static Exception Finalizer(MovementComponent __instance, bool from_script,
            SpawnSync.StoryGuestGoToHandoff __state, Exception __exception)
        {
            if (from_script && __state != null && NativeCompletionCallbackField != null)
            {
                Delegate currentCompletion = NativeCompletionCallbackField.GetValue(__instance) as Delegate;
                __state.Owner?.CompleteStoryGuestGoToHandoff(__state, currentCompletion);
            }
            return __exception;
        }
    }

    /// <summary>
    /// A walk that completes ends its records on the host and the runner, including walks to a game object or a
    /// position, which have no GD point arrival. OnComplete runs its callback after this record is cleared.
    /// </summary>
    [HarmonyPatch(typeof(MovementComponent), "OnComplete")]
    internal static class NpcStoryWalkCompletePatches
    {
        [HarmonyPostfix]
        internal static void Postfix(MovementComponent __instance)
        {
            SpawnSync.Instance?.ObserveStoryWalkArrival(__instance?.wgo);
        }
    }

    [HarmonyPatch(typeof(MovementComponent), nameof(MovementComponent.SetSpeed))]
    internal static class NpcStoryWalkSetSpeedPatches
    {
        [HarmonyPostfix]
        internal static void Postfix(MovementComponent __instance, float speed)
        {
            SpawnSync.Instance?.CompleteStoryWalkStart(__instance, speed);
        }
    }

    [HarmonyPatch(typeof(MovementComponent), nameof(MovementComponent.StopMovement))]
    internal static class NpcStoryWalkStopPatches
    {
        [HarmonyPrefix]
        internal static void Prefix(MovementComponent __instance)
        {
            SpawnSync.Instance?.NoteStoryWalkInterrupted(__instance);
        }
    }

    /// <summary>
    /// A path failure (no path found, or a stuck NPC) ends the walk without a StopMovement call: the native
    /// OnPathFailed changes the movement state itself. The prefix runs while the state is still GoTo, so the
    /// runner's walk is published through the same stop frames an interrupted walk uses.
    /// </summary>
    [HarmonyPatch(typeof(MovementComponent), "OnPathFailed")]
    internal static class NpcStoryWalkPathFailedPatches
    {
        /// <summary>
        /// Runs after the other OnPathFailed prefixes. The mod's own path recovery (MovementPathFailureDiagnostic)
        /// takes over a cutscene or interaction actor's failed route, parks it out of the walking state and
        /// skips the native method: its walk is not interrupted, it is finished there, and the runner's walk
        /// then ends through the native completion. This prefix publishes a stop only when the native method runs.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        internal static void Prefix(MovementComponent __instance, bool __runOriginal = true)
        {
            if (!__runOriginal) return;
            SpawnSync.Instance?.NoteStoryWalkInterrupted(__instance);
        }
    }
}
