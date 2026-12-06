using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Marks the window in which a day-schedule timer runs on the host (decisions 84 and 85, d-npc1).
    /// The timer event is delivered synchronously to the NPC's flow script, so a Flow_GoTo it starts
    /// is seen inside the window. Each hook returns at once outside a host session.
    /// </summary>
    [HarmonyPatch(
        typeof(WorldGameObject),
        nameof(WorldGameObject.FireEvent),
        new System.Type[] { typeof(string), typeof(float) })]
    internal static class NpcScheduleFireEventPatches
    {
        [HarmonyPrefix]
        internal static void Prefix(WorldGameObject __instance, string event_id, float delay, out object __state)
        {
            __state = SpawnSync.Instance?.BeginScheduleEvent(__instance, event_id, delay);
        }

        [HarmonyPostfix]
        internal static void Postfix(WorldGameObject __instance, string event_id, object __state)
        {
            SpawnSync.Instance?.EndScheduleEvent(__instance, event_id, __state);
        }

        [HarmonyFinalizer]
        internal static System.Exception Finalizer(object __state, System.Exception __exception)
        {
            if (__exception != null)
                SpawnSync.Instance?.CancelScheduleEvent(__state);
            return __exception;
        }
    }

    /// <summary>
    /// Records a host schedule walk from its native GoTo, and releases a guest's presentation lease
    /// when the guest's own route starts a walk for that NPC. The parameter names match the
    /// GameObject overload that Flow_GoTo calls.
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
    internal static class NpcScheduleGoToPatches
    {
        [HarmonyPrefix]
        internal static void Prefix(MovementComponent __instance)
        {
            SpawnSync.Instance?.YieldScheduleGuestWalkToNativeGoTo(__instance?.wgo);
        }

        [HarmonyPostfix]
        internal static void Postfix(MovementComponent __instance, GDPoint target_gdp, string event_on_complete)
        {
            SpawnSync.Instance?.RecordScheduleGoTo(__instance, target_gdp, event_on_complete);
        }
    }
}
