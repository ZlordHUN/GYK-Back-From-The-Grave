using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer.Progression
{
    /// <summary>
    /// Exact native camera API/retention shape required before remote observer
    /// camera ownership is enabled. This is reflection metadata only; it does
    /// not execute game methods or copy native implementation code.
    /// </summary>
    internal sealed class ObserverCameraNativeBindings
    {
        private const BindingFlags StaticFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags InstanceFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        private readonly Dictionary<string, MethodInfo> methods;
        private readonly MethodInfo[] allMethods;

        private ObserverCameraNativeBindings(
            Type cameraToolsType,
            Type controllerType,
            Type targetType,
            PropertyInfo controllerProperty,
            PropertyInfo controllerInstanceProperty,
            FieldInfo currentTargets,
            FieldInfo storedTargets,
            FieldInfo cinematicTargets,
            FieldInfo cameraFlyedToTarget,
            FieldInfo targetTransform,
            Dictionary<string, MethodInfo> methods)
        {
            CameraToolsType = cameraToolsType;
            ControllerType = controllerType;
            CameraTargetType = targetType;
            ControllerProperty = controllerProperty;
            ControllerInstanceProperty = controllerInstanceProperty;
            CurrentTargetsField = currentTargets;
            StoredTargetsField = storedTargets;
            CinematicTargetsField = cinematicTargets;
            CameraFlyedToTargetField = cameraFlyedToTarget;
            TargetTransformField = targetTransform;
            this.methods = methods;
            var unique = new HashSet<MethodInfo>();
            foreach (MethodInfo method in methods.Values)
                unique.Add(method);
            allMethods = new MethodInfo[unique.Count];
            unique.CopyTo(allMethods);
        }

        internal Type CameraToolsType { get; }
        internal Type ControllerType { get; }
        internal Type CameraTargetType { get; }
        internal PropertyInfo ControllerProperty { get; }
        internal PropertyInfo ControllerInstanceProperty { get; }
        internal FieldInfo CurrentTargetsField { get; }
        internal FieldInfo StoredTargetsField { get; }
        internal FieldInfo CinematicTargetsField { get; }
        internal FieldInfo CameraFlyedToTargetField { get; }
        internal FieldInfo TargetTransformField { get; }

        internal MethodInfo[] AllMethods => allMethods;

        internal MethodInfo GetMethod(string key) => methods[key];

        internal bool TryCaptureState(out ObserverCameraNativeState state)
        {
            state = null;
            try
            {
                object controller = ControllerProperty.GetValue(null, null);
                object controllerInstance =
                    ControllerInstanceProperty.GetValue(null, null);
                if (!ObserverCameraPresentationAuthority.IsAlive(controller) ||
                    !ControllerType.IsInstanceOfType(controller) ||
                    !ObserverCameraPresentationAuthority.IsAlive(controllerInstance) ||
                    !ReferenceEquals(controller, controllerInstance))
                    return false;

                object currentTargets = CurrentTargetsField.GetValue(controller);
                object storedTargets = StoredTargetsField.GetValue(null);
                object cinematicTargets = CinematicTargetsField.GetValue(null);
                if (currentTargets == null || storedTargets == null ||
                    cinematicTargets == null)
                {
                    return false;
                }

                state = new ObserverCameraNativeState(
                    controller,
                    (bool)CameraFlyedToTargetField.GetValue(null),
                    currentTargets,
                    CaptureCameraTargets((IList)currentTargets),
                    storedTargets,
                    CaptureCameraTargets((IList)storedTargets),
                    cinematicTargets,
                    CaptureTransforms((IList)cinematicTargets));
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal bool StillMatches(ObserverCameraNativeState expected)
        {
            if (expected == null || !TryCaptureState(out ObserverCameraNativeState current))
                return false;

            return MatchesState(expected, current);
        }

        internal bool MatchesState(
            ObserverCameraNativeState expected,
            ObserverCameraNativeState current)
        {
            if (expected == null || current == null)
                return false;

            return ReferenceEquals(expected.Controller, current.Controller) &&
                   expected.CameraFlyedToTarget == current.CameraFlyedToTarget &&
                   ReferenceEquals(expected.CurrentTargetsList, current.CurrentTargetsList) &&
                   SameIdentitySequence(expected.CurrentTargets, current.CurrentTargets) &&
                   ReferenceEquals(expected.StoredTargetsList, current.StoredTargetsList) &&
                   SameIdentitySequence(expected.StoredTargets, current.StoredTargets) &&
                   ReferenceEquals(expected.CinematicTargetsList, current.CinematicTargetsList) &&
                   SameIdentitySequence(expected.CinematicTargets, current.CinematicTargets);
        }

        internal bool TryCaptureState(
            out object controller,
            out object currentTargets,
            out object storedTargets,
            out object cinematicTargets)
        {
            controller = null;
            currentTargets = null;
            storedTargets = null;
            cinematicTargets = null;
            if (!TryCaptureState(out ObserverCameraNativeState state))
                return false;

            controller = state.Controller;
            currentTargets = state.CurrentTargetsList;
            storedTargets = state.StoredTargetsList;
            cinematicTargets = state.CinematicTargetsList;
            return true;
        }

        internal object ReadTargetTransform(object cameraTarget)
        {
            return cameraTarget == null
                ? null
                : TargetTransformField.GetValue(cameraTarget);
        }

        internal static bool TryCreate(
            Type cameraToolsType,
            out ObserverCameraNativeBindings bindings,
            out string error)
        {
            bindings = null;
            error = null;
            if (cameraToolsType == null || cameraToolsType.FullName != "CameraTools")
            {
                error = "CameraTools type was not found";
                return false;
            }

            Type transformType = FindType(cameraToolsType, "UnityEngine.Transform");
            Type vector2Type = FindType(cameraToolsType, "UnityEngine.Vector2");
            Type worldGameObjectType = FindType(cameraToolsType, "WorldGameObject");
            Type callbackType = FindType(cameraToolsType, "GJCommons+VoidDelegate");
            Type controllerType = FindType(
                cameraToolsType,
                "Com.LuisPedroFonseca.ProCamera2D.ProCamera2D");
            Type cameraTargetType = FindType(
                cameraToolsType,
                "Com.LuisPedroFonseca.ProCamera2D.CameraTarget");
            if (transformType == null || vector2Type == null ||
                worldGameObjectType == null || callbackType == null ||
                controllerType == null || cameraTargetType == null)
            {
                error = "One or more required native camera types were unavailable";
                return false;
            }

            var expected = new Dictionary<string, Type[]>(StringComparer.Ordinal)
            {
                { "CameraFlyTo", new[] { transformType, callbackType, typeof(float) } },
                { "CameraFlyBack", new[] { callbackType, typeof(float) } },
                { "CameraCinematicFly", new[] { transformType, callbackType, typeof(float) } },
                { "PlayCinematics", new[] { transformType, typeof(float), typeof(float), callbackType } },
                { "StopCinematics", Type.EmptyTypes },
                { "StoreCameraTargets", Type.EmptyTypes },
                { "RestoreCameraTargets", new[] { typeof(float) } },
                { "AddToCameraTargets", new[] { transformType, typeof(bool), typeof(float) } },
                { "RemoveFromCameraTargets", new[] { transformType, typeof(float) } },
                { "MoveToPos", new[] { vector2Type } },
                { "Init", Type.EmptyTypes },
                { "ReCache", Type.EmptyTypes }
            };

            var methods = new Dictionary<string, MethodInfo>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, Type[]> item in expected)
            {
                MethodInfo method = FindExactStaticMethod(
                    cameraToolsType,
                    item.Key,
                    item.Value);
                if (method == null)
                {
                    error = "Required native camera method shape unavailable: " +
                            item.Key;
                    return false;
                }
                methods.Add(item.Key, method);
            }

            // The WorldGameObject overload is a wrapper around the exact
            // Transform overload. Bind and observe it too so takeover begins
            // before wrapper callbacks or nested cinematic work can run.
            MethodInfo worldCinematic = FindExactStaticMethod(
                cameraToolsType,
                "PlayCinematics",
                new[] { worldGameObjectType, typeof(float), typeof(float), callbackType });
            if (worldCinematic == null)
            {
                error = "Required native PlayCinematics(WorldGameObject, ...) shape unavailable";
                return false;
            }
            methods.Add("PlayCinematicsWorldGameObject", worldCinematic);

            MethodInfo controllerAddCameraTarget = controllerType.GetMethod(
                "AddCameraTarget",
                InstanceFlags,
                null,
                new[] { transformType, typeof(float), typeof(float), typeof(float), vector2Type },
                null);
            if (controllerAddCameraTarget == null ||
                controllerAddCameraTarget.IsStatic ||
                controllerAddCameraTarget.ReturnType != cameraTargetType)
            {
                error = "Required native ProCamera2D.AddCameraTarget shape unavailable";
                return false;
            }
            methods.Add("ControllerAddCameraTarget", controllerAddCameraTarget);

            MethodInfo controllerMoveCameraInstantly = controllerType.GetMethod(
                "MoveCameraInstantlyToPosition",
                InstanceFlags,
                null,
                new[] { vector2Type },
                null);
            MethodInfo controllerResetMovement = controllerType.GetMethod(
                "ResetMovement",
                InstanceFlags,
                null,
                Type.EmptyTypes,
                null);
            if (controllerMoveCameraInstantly == null ||
                controllerMoveCameraInstantly.IsStatic ||
                controllerMoveCameraInstantly.ReturnType != typeof(void) ||
                controllerResetMovement == null ||
                controllerResetMovement.IsStatic ||
                controllerResetMovement.ReturnType != typeof(void))
            {
                error = "Required native ProCamera2D instant-move/reset continuation shapes unavailable";
                return false;
            }
            methods.Add("ControllerMoveCameraInstantly", controllerMoveCameraInstantly);
            methods.Add("ControllerResetMovement", controllerResetMovement);

            PropertyInfo controllerInstanceProperty = controllerType.GetProperty(
                "Instance",
                StaticFlags);

            PropertyInfo controllerProperty = cameraToolsType.GetProperty(
                "pro_cam",
                StaticFlags);
            FieldInfo storedTargets = cameraToolsType.GetField(
                "_stored_camera_targets",
                StaticFlags);
            FieldInfo cinematicTargets = cameraToolsType.GetField(
                "_cinematic_targets",
                StaticFlags);
            FieldInfo cameraFlyedToTarget = cameraToolsType.GetField(
                "_camera_flyed_to_target",
                StaticFlags);
            FieldInfo currentTargets = controllerType.GetField(
                "CameraTargets",
                InstanceFlags);
            FieldInfo targetTransform = cameraTargetType.GetField(
                "TargetTransform",
                InstanceFlags);
            Type listOfTargets = typeof(List<>).MakeGenericType(cameraTargetType);
            Type listOfTransforms = typeof(List<>).MakeGenericType(transformType);
            if (controllerInstanceProperty?.GetMethod == null ||
                !controllerInstanceProperty.GetMethod.IsStatic ||
                controllerInstanceProperty.PropertyType != controllerType ||
                controllerProperty?.GetMethod == null ||
                !controllerProperty.GetMethod.IsStatic ||
                controllerProperty.PropertyType != controllerType ||
                storedTargets == null || !storedTargets.IsStatic ||
                storedTargets.FieldType != listOfTargets ||
                cinematicTargets == null || !cinematicTargets.IsStatic ||
                cinematicTargets.FieldType != listOfTransforms ||
                cameraFlyedToTarget == null || !cameraFlyedToTarget.IsStatic ||
                cameraFlyedToTarget.FieldType != typeof(bool) ||
                currentTargets == null || currentTargets.IsStatic ||
                currentTargets.FieldType != listOfTargets ||
                targetTransform == null || targetTransform.IsStatic ||
                targetTransform.FieldType != transformType)
            {
                error = "Required native camera controller/target retention field shape unavailable";
                return false;
            }

            bindings = new ObserverCameraNativeBindings(
                cameraToolsType,
                controllerType,
                cameraTargetType,
                controllerProperty,
                controllerInstanceProperty,
                currentTargets,
                storedTargets,
                cinematicTargets,
                cameraFlyedToTarget,
                targetTransform,
                methods);
            return true;
        }

        private static MethodInfo FindExactStaticMethod(
            Type type,
            string name,
            Type[] parameterTypes)
        {
            MethodInfo method = type.GetMethod(name, StaticFlags, null, parameterTypes, null);
            return method != null && method.ReturnType == typeof(void)
                ? method
                : null;
        }

        private static Type FindType(Type cameraToolsType, string fullName)
        {
            Type found = cameraToolsType.Assembly.GetType(fullName, false);
            if (found != null)
                return found;

            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < loaded.Length; i++)
            {
                found = loaded[i].GetType(fullName, false);
                if (found != null)
                    return found;
            }

            return null;
        }

        private object[] CaptureCameraTargets(IList targets)
        {
            var snapshot = new object[targets.Count * 2];
            for (int i = 0; i < targets.Count; i++)
            {
                object target = targets[i];
                snapshot[i * 2] = target;
                snapshot[(i * 2) + 1] = ReadTargetTransform(target);
            }
            return snapshot;
        }

        private static object[] CaptureTransforms(IList transforms)
        {
            var snapshot = new object[transforms.Count];
            transforms.CopyTo(snapshot, 0);
            return snapshot;
        }

        private static bool SameIdentitySequence(object[] left, object[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            for (int i = 0; i < left.Length; i++)
            {
                if (!ReferenceEquals(left[i], right[i]))
                    return false;
            }
            return true;
        }
    }

    internal sealed class ObserverCameraNativeState
    {
        internal ObserverCameraNativeState(
            object controller,
            bool cameraFlyedToTarget,
            object currentTargetsList,
            object[] currentTargets,
            object storedTargetsList,
            object[] storedTargets,
            object cinematicTargetsList,
            object[] cinematicTargets)
        {
            Controller = controller;
            CameraFlyedToTarget = cameraFlyedToTarget;
            CurrentTargetsList = currentTargetsList;
            CurrentTargets = currentTargets;
            StoredTargetsList = storedTargetsList;
            StoredTargets = storedTargets;
            CinematicTargetsList = cinematicTargetsList;
            CinematicTargets = cinematicTargets;
        }

        internal object Controller { get; }
        internal bool CameraFlyedToTarget { get; }
        internal object CurrentTargetsList { get; }
        internal object[] CurrentTargets { get; }
        internal object StoredTargetsList { get; }
        internal object[] StoredTargets { get; }
        internal object CinematicTargetsList { get; }
        internal object[] CinematicTargets { get; }
    }
}
