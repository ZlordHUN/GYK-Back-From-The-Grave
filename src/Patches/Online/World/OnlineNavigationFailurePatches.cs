using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Pathfinding;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Main-thread capability lookup for the native methods whose failures we
    /// observe. Interface maps include explicit Recast implementations and shared
    /// inherited initializers without patching the same method multiple times.
    /// Unknown replacement implementations fall back to native rescan handling.
    /// </summary>
    internal static class OnlineNavigationFailurePatches
    {
        private const int MaxCachedTypes = 32;
        private sealed class NativeMethodIdentity : IEqualityComparer<MethodInfo>
        {
            // Interface maps may expose an inherited method with a different
            // ReflectedType. Patch its one declaring native method only once.
            public bool Equals(MethodInfo left, MethodInfo right) =>
                ReferenceEquals(left, right) || (left != null && right != null &&
                left.Module == right.Module && left.MetadataToken == right.MetadataToken &&
                left.DeclaringType == right.DeclaringType);
            public int GetHashCode(MethodInfo method) =>
                unchecked((method.Module.GetHashCode() * 397) ^ method.MetadataToken ^
                method.DeclaringType.GetHashCode());
        }
        private static readonly HashSet<MethodInfo> observedAreaMethods = BuildAreaMethods();
        private static readonly MethodInfo[] observedPathMethods = BuildPathMethods();
        private static readonly Dictionary<Type, bool> supportedTypes = new Dictionary<Type, bool>();
        private static readonly IEnumerable<MethodBase> areaTargets =
            Array.AsReadOnly(ToMethodBases(observedAreaMethods));
        private static readonly IEnumerable<MethodBase> pathTargets =
            Array.AsReadOnly(ToMethodBases(observedPathMethods));

        internal static IEnumerable<MethodBase> AreaTargets() => areaTargets;
        internal static IEnumerable<MethodBase> PathTargets() => pathTargets;

        internal static bool SupportsGraphs(NavGraph[] graphs)
        {
            if (graphs == null || observedPathMethods.Length != 2) return false;
            for (int i = 0; i < graphs.Length; i++)
            {
                // Plain graph objects and null optional slots require no area
                // observer. Flood fill is covered by the path-level finalizer.
                var graph = graphs[i];
                if (!(graph is IUpdatableGraph)) continue;
                Type type = graph.GetType();
                if (!supportedTypes.TryGetValue(type, out bool supported))
                {
                    supported = HasObservedMap(type);
                    // The cache is a performance hint, never an admission history.
                    // Keep uncommon runtime type churn bounded; uncached types
                    // still receive the same complete interface-map check.
                    if (supportedTypes.Count < MaxCachedTypes)
                        supportedTypes.Add(type, supported);
                }
                if (!supported) return false;
            }
            return true;
        }

        private static bool HasObservedMap(Type type)
        {
            if (!TryAreaMap(type, out var methods)) return false;
            return observedAreaMethods.Contains(methods[0]) &&
                observedAreaMethods.Contains(methods[1]);
        }

        private static HashSet<MethodInfo> BuildAreaMethods()
        {
            var methods = new HashSet<MethodInfo>(new NativeMethodIdentity());
            foreach (Type type in new[] { typeof(GridGraph), typeof(LayerGridGraph),
                typeof(PointGraph), typeof(RecastGraph), typeof(NavMeshGraph) })
            {
                if (!TryAreaMap(type, out var mapped)) continue;
                methods.Add(mapped[0]);
                methods.Add(mapped[1]);
            }
            return methods;
        }

        private static bool TryAreaMap(Type type, out MethodInfo[] methods)
        {
            methods = null;
            try
            {
                InterfaceMapping map = type.GetInterfaceMap(typeof(IUpdatableGraph));
                MethodInfo area = null, init = null;
                for (int i = 0; i < map.InterfaceMethods.Length; i++)
                {
                    MethodInfo method = map.InterfaceMethods[i];
                    if (method.Name != "UpdateArea" && method.Name != "UpdateAreaInit") continue;
                    ParameterInfo[] parameters = method.GetParameters();
                    MethodInfo target = map.TargetMethods[i];
                    if (method.ReturnType != typeof(void) || parameters.Length != 1 ||
                        parameters[0].ParameterType != typeof(GraphUpdateObject) ||
                        target == null || target.IsAbstract || target.ContainsGenericParameters)
                        return false;
                    if (method.Name == "UpdateArea") area = target;
                    else init = target;
                }
                if (area == null || init == null) return false;
                methods = new[] { area, init };
                return true;
            }
            catch (Exception) { return false; }
        }

        private static MethodInfo[] BuildPathMethods()
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            MethodInfo process = typeof(AstarPath).GetMethod("ProcessGraphUpdates", flags, null, new[] { typeof(bool) }, null);
            MethodInfo flood = typeof(AstarPath).GetMethod("FloodFill", flags, null, new[] { typeof(int) }, null);
            if (process == null || process.ReturnType != typeof(bool) ||
                flood == null || flood.ReturnType != typeof(void)) return new MethodInfo[0];
            return new[] { process, flood };
        }

        private static MethodBase[] ToMethodBases(IEnumerable<MethodInfo> methods)
        {
            var result = new List<MethodBase>();
            foreach (MethodInfo method in methods) result.Add(method);
            return result.ToArray();
        }
    }

    [HarmonyPatch]
    internal static class OnlineNavigationAreaFailurePatch
    {
        [HarmonyTargetMethods]
        internal static IEnumerable<MethodBase> TargetMethods() => OnlineNavigationFailurePatches.AreaTargets();

        // Native asynchronous work catches exceptions outside UpdateArea/Init.
        // This finalizer sees the original exception before it is swallowed.
        // The recorder only sets a managed ticket flag; no Unity or logging here.
        [HarmonyFinalizer]
        internal static void Finalizer(GraphUpdateObject __0, Exception __exception)
        {
            if (__exception != null) OnlineNavigationRescanPatches.RecordAreaFailure(__0);
        }
    }

    [HarmonyPatch]
    internal static class OnlineNavigationPathFailurePatch
    {
        [HarmonyTargetMethods]
        internal static IEnumerable<MethodBase> TargetMethods() => OnlineNavigationFailurePatches.PathTargets();

        // ProcessGraphUpdates can throw and be removed from the native work
        // queue. FloodFill can throw on the async worker and be swallowed there.
        // Do not replace, suppress or log the native exception in either case.
        [HarmonyFinalizer]
        internal static void Finalizer(AstarPath __instance, Exception __exception)
        {
            if (__exception != null) OnlineNavigationRescanPatches.RecordPathFailure(__instance);
        }
    }
}
