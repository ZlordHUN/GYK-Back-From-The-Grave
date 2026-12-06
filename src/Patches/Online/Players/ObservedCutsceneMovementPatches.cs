using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using UnityEngine;

namespace GraveyardKeeperCoop.Patches
{
    [HarmonyPatch]
    internal static class ObservedNativeMovementContinuationPatch
    {
        private const BindingFlags InstanceMembers = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic;

        internal static IEnumerable<MethodBase> TargetMethods()
        {
            var methods = new List<MethodBase>();
            bool allResolved = true;
            foreach (ObservedNativeMovementTranspilerTarget target in
                Enum.GetValues(typeof(ObservedNativeMovementTranspilerTarget)))
            {
                MethodBase method = ResolveTranspilerTarget(target);
                if (method == null)
                {
                    allResolved = false;
                    ObservedNativeMovementCommandFence.ReportPatchValidation((int)target, false);
                    continue;
                }
                methods.Add(method);
            }
            if (methods.Distinct().Count() != Enum.GetValues(typeof(ObservedNativeMovementTranspilerTarget)).Length)
                allResolved = false;
            if (!allResolved)
                ObservedNativeMovementCommandFence.ReportPatchValidation(-1, false);
            return methods;
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions,
            ILGenerator generator,
            MethodBase __originalMethod)
        {
            if (!TryGetTranspilerTarget(__originalMethod, out ObservedNativeMovementTranspilerTarget target))
            {
                ObservedNativeMovementCommandFence.ReportPatchValidation(-1, false);
                return instructions ?? Enumerable.Empty<CodeInstruction>();
            }
            return ObservedNativeMovementContinuationTranspiler.Rewrite(
                instructions, generator, __originalMethod, target);
        }

        private static MethodBase ResolveTranspilerTarget(
            ObservedNativeMovementTranspilerTarget target)
        {
            switch (target)
            {
                case ObservedNativeMovementTranspilerTarget.GoTo:
                    return Method("GoTo", typeof(Vector2), typeof(bool), typeof(GJCommons.VoidDelegate),
                        typeof(GJCommons.VoidDelegate), typeof(bool), typeof(MovementComponent.GoToMethod),
                        typeof(string), typeof(uint?), typeof(bool), typeof(GDPoint));
                case ObservedNativeMovementTranspilerTarget.FollowTarget:
                    return Method("FollowTarget", typeof(Transform), typeof(float),
                        typeof(GJCommons.VoidDelegate), typeof(bool), typeof(string));
                case ObservedNativeMovementTranspilerTarget.StopMovement:
                    return Method("StopMovement", Type.EmptyTypes);
                case ObservedNativeMovementTranspilerTarget.UpdateFollowing:
                    return Method("UpdateFollowing", typeof(float));
                case ObservedNativeMovementTranspilerTarget.UpdateGoToVector:
                    return Method("UpdateGoToVector", Type.EmptyTypes);
                case ObservedNativeMovementTranspilerTarget.OnCameToLastPoint:
                    return Method("OnCameToLastPoint", typeof(bool));
                case ObservedNativeMovementTranspilerTarget.ChangeMovementState:
                    return Method("ChangeMovementState", typeof(MovementComponent.MovementState),
                        typeof(bool), typeof(bool));
                case ObservedNativeMovementTranspilerTarget.OnComplete:
                    return Method("OnComplete", Type.EmptyTypes);
                case ObservedNativeMovementTranspilerTarget.OnPathFailed:
                    return Method("OnPathFailed", Type.EmptyTypes);
                case ObservedNativeMovementTranspilerTarget.UpdatePathfinding:
                    return Method("UpdatePathfinding", typeof(float));
                case ObservedNativeMovementTranspilerTarget.FixedUpdateComponent:
                    return Method("FixedUpdateComponent", typeof(float));
                case ObservedNativeMovementTranspilerTarget.StopFollowByDelay:
                    return Method("StopFollowByDelay", typeof(float));
                case ObservedNativeMovementTranspilerTarget.GoToCompletionCallback:
                    return GoToCompletionCallback();
                case ObservedNativeMovementTranspilerTarget.RestoreSpeedAfterWalking:
                    return Method("RestoreSpeedAfterWalking", Type.EmptyTypes);
                default:
                    return null;
            }
        }

        private static MethodInfo Method(string name, params Type[] parameters) =>
            typeof(MovementComponent).GetMethod(name, InstanceMembers, null, parameters, null);

        private static MethodInfo GoToCompletionCallback()
        {
            Type closure = typeof(MovementComponent).GetNestedType(
                "<>c__DisplayClass109_0", BindingFlags.NonPublic);
            return closure?.GetMethod("<GoTo>b__1", InstanceMembers, null, Type.EmptyTypes, null);
        }

        private static bool TryGetTranspilerTarget(
            MethodBase method,
            out ObservedNativeMovementTranspilerTarget target)
        {
            foreach (ObservedNativeMovementTranspilerTarget candidate in
                Enum.GetValues(typeof(ObservedNativeMovementTranspilerTarget)))
            {
                if (!Equals(ResolveTranspilerTarget(candidate), method))
                    continue;
                target = candidate;
                return true;
            }
            target = default;
            return false;
        }
    }

    [HarmonyPatch]
    internal static class ObservedNativeMovementCommandEntryPatch
    {
        private const BindingFlags InstanceMembers = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static readonly HashSet<string> entryMethodNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "GoTo", "FollowTarget", "StopMovement", "SetSpeed", "ChangeMovementState",
            "StopImmediate", "UpdateMovement", "StopFollowByDelay", "Unstuck",
            "DeserializeMovementComponent", "CurveMoveTo", "GoToVector", "UpdateGoToVector",
            "FixedUpdateComponent", "UpdatePathfinding", "SetMovementDir", "OnComplete",
            "UpdateFollowing", "OnCameToLastPoint", "OnPathFailed", "RestoreSpeedAfterWalking"
        };

        internal static IEnumerable<MethodBase> TargetMethods()
        {
            var methods = typeof(MovementComponent).GetMethods(InstanceMembers)
                .Where(method => entryMethodNames.Contains(method.Name))
                .Cast<MethodBase>()
                .ToList();
            Type closure = typeof(MovementComponent).GetNestedType(
                "<>c__DisplayClass109_0", BindingFlags.NonPublic);
            MethodBase callback = closure?.GetMethod(
                "<GoTo>b__1", InstanceMembers, null, Type.EmptyTypes, null);
            if (callback != null)
                methods.Add(callback);
            bool complete = methods.Count != 0 && callback != null &&
                entryMethodNames.All(name => methods.Any(method => method.Name == name));
            ObservedNativeMovementCommandFence.ReportEntryPatchValidation(complete);
            return methods.Distinct().ToArray();
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(
            object __instance,
            MethodBase __originalMethod,
            ref ObservedNativeMovementCallCookie __state)
        {
            __state = null;
            if (__instance is MovementComponent movement)
            {
                ObservedNativeMovementEntryKind kind = EntryKind(__originalMethod);
                if (kind == ObservedNativeMovementEntryKind.ChangeMovementState)
                    ObservedCutsceneMovement.BeforeMovementStateChange(movement);

                if (kind == ObservedNativeMovementEntryKind.FixedUpdateComponent &&
                    !ObservedCutsceneMovement.BeforeFixedUpdate(movement))
                    return false;

                if (IsRouteContinuation(kind))
                {
                    if (!ObservedCutsceneMovement.TryEnterNativeRouteContinuation(
                            movement, kind, out __state))
                        return false;
                    // A non-observed/foreign route may have no lease cookie.
                    // Still enter the fence when present so a synchronous
                    // foreign writer nested under an older observed call gets
                    // an unowned shadow frame and its vanilla tail can run.
                    if (__state == null)
                        __state = ObservedNativeMovementCommandFence.EnterNativeCall(movement, kind);
                    if (kind == ObservedNativeMovementEntryKind.OnPathFailed)
                        return ObservedCutsceneMovement.OnPathFailed(movement);
                    return true;
                }

                __state = ObservedNativeMovementCommandFence.EnterNativeCall(movement, kind);
                return __state == null || __state.RunOriginal;
            }

            FieldInfo movementField = ObservedNativeMovementContinuationTranspiler
                .GetCapturedMovementField(__instance?.GetType());
            MovementComponent capturedMovement = movementField?.GetValue(__instance) as MovementComponent;
            if (capturedMovement == null)
                return true;
            __state = ObservedNativeMovementCommandFence.EnterGoToCompletionCallback(
                capturedMovement, __instance, __originalMethod);
            return __state == null || __state.RunOriginal;
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(
            Exception __exception,
            ObservedNativeMovementCallCookie __state) =>
            ObservedNativeMovementCommandFence.ExitNativeCall(__state, __exception);

        private static bool IsRouteContinuation(ObservedNativeMovementEntryKind kind) =>
            kind == ObservedNativeMovementEntryKind.FixedUpdateComponent ||
            kind == ObservedNativeMovementEntryKind.UpdateFollowing ||
            kind == ObservedNativeMovementEntryKind.UpdateGoToVector ||
            kind == ObservedNativeMovementEntryKind.UpdatePathfinding ||
            kind == ObservedNativeMovementEntryKind.OnComplete ||
            kind == ObservedNativeMovementEntryKind.OnPathFailed ||
            kind == ObservedNativeMovementEntryKind.OnCameToLastPoint ||
            kind == ObservedNativeMovementEntryKind.StopFollowByDelay;

        private static ObservedNativeMovementEntryKind EntryKind(MethodBase method)
        {
            switch (method?.Name)
            {
                case "GoTo": return ObservedNativeMovementEntryKind.GoTo;
                case "FollowTarget": return ObservedNativeMovementEntryKind.FollowTarget;
                case "StopMovement": return ObservedNativeMovementEntryKind.StopMovement;
                case "SetSpeed": return ObservedNativeMovementEntryKind.SetSpeed;
                case "ChangeMovementState": return ObservedNativeMovementEntryKind.ChangeMovementState;
                case "StopImmediate": return ObservedNativeMovementEntryKind.StopImmediate;
                case "UpdateMovement": return ObservedNativeMovementEntryKind.UpdateMovement;
                case "StopFollowByDelay": return ObservedNativeMovementEntryKind.StopFollowByDelay;
                case "Unstuck": return ObservedNativeMovementEntryKind.Unstuck;
                case "DeserializeMovementComponent": return ObservedNativeMovementEntryKind.Deserialize;
                case "CurveMoveTo": return ObservedNativeMovementEntryKind.CurveMove;
                case "GoToVector": return ObservedNativeMovementEntryKind.GoToVector;
                case "UpdateGoToVector": return ObservedNativeMovementEntryKind.UpdateGoToVector;
                case "FixedUpdateComponent": return ObservedNativeMovementEntryKind.FixedUpdateComponent;
                case "UpdatePathfinding": return ObservedNativeMovementEntryKind.UpdatePathfinding;
                case "SetMovementDir": return ObservedNativeMovementEntryKind.SetMovementDir;
                case "OnComplete": return ObservedNativeMovementEntryKind.OnComplete;
                case "UpdateFollowing": return ObservedNativeMovementEntryKind.UpdateFollowing;
                case "OnCameToLastPoint": return ObservedNativeMovementEntryKind.OnCameToLastPoint;
                case "OnPathFailed": return ObservedNativeMovementEntryKind.OnPathFailed;
                case "RestoreSpeedAfterWalking": return ObservedNativeMovementEntryKind.RestoreSpeedAfterWalking;
                default: return default;
            }
        }
    }
}
