using System;
using System.Collections.Generic;
using System.Reflection;
using FlowCanvas.Nodes;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class StorySpawnerSyncPatch
    {
        private static readonly Dictionary<Type, FieldInfo> SpawnerFields = new Dictionary<Type, FieldInfo>();

        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (MethodBase method in FindCallbacks(typeof(Flow_ActivateSpawners))) yield return method;
        }

        private static IEnumerable<MethodBase> FindCallbacks(Type type)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            FieldInfo spawner = null;
            foreach (FieldInfo field in type.GetFields(flags))
                if (field.FieldType == typeof(MobSpawner)) spawner = field;
            if (spawner != null)
                foreach (MethodInfo method in type.GetMethods(flags))
                    if (method.Name.Contains("<RegisterPorts>") && method.ReturnType == typeof(void) &&
                        method.GetParameters().Length == 0)
                    {
                        SpawnerFields[type] = spawner;
                        yield return method;
                    }
            foreach (Type nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                foreach (MethodBase method in FindCallbacks(nested)) yield return method;
        }

        [HarmonyPrefix]
        private static bool Prefix(object __instance) =>
            __instance == null || !SpawnerFields.TryGetValue(__instance.GetType(), out FieldInfo field) ||
            CombatSync.BeforeStorySpawner(field.GetValue(__instance) as MobSpawner);
    }
}
