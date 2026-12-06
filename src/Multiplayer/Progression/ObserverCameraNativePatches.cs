using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace GraveyardKeeperCoop.Multiplayer.Progression
{
    /// <summary>
    /// Installs the complete, validated native camera takeover surface as one
    /// optional adapter. It deliberately has no Harmony attributes so a missing
    /// game-version target cannot abort global PatchAll startup.
    /// </summary>
    internal static class ObserverCameraNativePatches
    {
        private static readonly object InstallGate = new object();
        private static readonly MethodInfo PrefixMethod = typeof(ObserverCameraNativePatches)
            .GetMethod(nameof(Prefix), BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly MethodInfo FinalizerMethod = typeof(ObserverCameraNativePatches)
            .GetMethod(nameof(Finalizer), BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly MethodInfo ContinuationTranspilerMethod =
            typeof(ObserverCameraNativePatches).GetMethod(
                nameof(ContinuationTranspiler),
                BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly MethodInfo ShouldRunContinuationMethod =
            typeof(ObserverCameraNativePatches).GetMethod(
                nameof(ShouldRunOwnedNativeContinuation),
                BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly MethodInfo ShouldRunNativeBodyMethod =
            typeof(ObserverCameraNativePatches).GetMethod(
                nameof(ShouldRunOwnedNativeBody),
                BindingFlags.Static | BindingFlags.NonPublic);

        private static Harmony installedHarmony;
        private static ObserverCameraLeaseOwner installedOwner;
        private static MethodInfo[] installedTargets;
        private static MethodInfo[] pendingTargets;
        private static ObserverCameraNativeBindings installedBindings;
        private static Func<StackFrame, MethodBase> managedCallerResolver =
            frame => frame?.GetMethod();
        private static ObserverCameraNativeBindings pendingBindings;
        private static readonly HashSet<MethodInfo> rewrittenContinuations =
            new HashSet<MethodInfo>();
        private static bool storeContinuationValidated;
        private static bool restoreContinuationValidated;
        private static bool flyToFlagContinuationValidated;
        private static bool flyBackFlagContinuationValidated;
        private static bool continuationRewriteFailed;
        private static bool nativeBodyRewriteFailed;
        private static bool installedContinuationRewriteInvalidated;

        internal static bool TryInstall(
            Harmony harmony,
            ObserverCameraLeaseOwner owner,
            Type cameraToolsType,
            out string error)
        {
            return TryInstallCore(
                harmony,
                owner,
                cameraToolsType,
                null,
                out error);
        }

        /// <summary>
        /// Deterministic rollback probe. It exercises the same registration
        /// path as production and injects failure only after the requested
        /// number of exact camera hooks has successfully been applied.
        /// </summary>
        internal static bool TryInstallForTest(
            Harmony harmony,
            ObserverCameraLeaseOwner owner,
            Type cameraToolsType,
            int failAfterSuccessfulTargetCount,
            out string error)
        {
            if (failAfterSuccessfulTargetCount < 1)
            {
                error = "rollback probe requires at least one successfully patched target";
                return false;
            }

            return TryInstallCore(
                harmony,
                owner,
                cameraToolsType,
                (successfulCount, _) =>
                {
                    if (successfulCount == failAfterSuccessfulTargetCount)
                    {
                        throw new InvalidOperationException(
                            "Injected observer camera registration failure");
                    }
                },
                out error);
        }

        private static bool TryInstallCore(
            Harmony harmony,
            ObserverCameraLeaseOwner owner,
            Type cameraToolsType,
            Action<int, MethodInfo> afterTargetPatched,
            out string error)
        {
            error = "observer camera hooks could not be installed";
            if (harmony == null || owner == null)
            {
                error = "observer camera adapter is missing Harmony or its lease owner";
                return false;
            }

            lock (InstallGate)
            {
                if (installedHarmony != null)
                {
                    if (ReferenceEquals(installedHarmony, harmony) &&
                        ReferenceEquals(installedOwner, owner) &&
                        installedTargets != null)
                    {
                        if (installedContinuationRewriteInvalidated ||
                            !owner.IsReady)
                        {
                            error = "observer camera native continuation adapter was invalidated";
                            return false;
                        }
                        error = string.Empty;
                        return true;
                    }

                    error = "observer camera native hooks are already owned by another adapter";
                    return false;
                }

                if (!ObserverCameraNativeBindings.TryCreate(
                        cameraToolsType,
                        out ObserverCameraNativeBindings bindings,
                        out error))
                {
                    return false;
                }
                if (PrefixMethod == null || FinalizerMethod == null)
                {
                    error = "observer camera Harmony callbacks are unavailable";
                    return false;
                }

                MethodInfo[] targets = bindings.AllMethods;
                var patched = new List<MethodInfo>(targets.Length);
                pendingBindings = bindings;
                pendingTargets = targets;
                installedContinuationRewriteInvalidated = false;
                rewrittenContinuations.Clear();
                storeContinuationValidated = false;
                restoreContinuationValidated = false;
                flyToFlagContinuationValidated = false;
                flyBackFlagContinuationValidated = false;
                continuationRewriteFailed = false;
                nativeBodyRewriteFailed = false;
                try
                {
                    for (int i = 0; i < targets.Length; i++)
                    {
                        MethodInfo target = targets[i];
                        // Register the rollback target before Patch: Harmony
                        // may partially apply a patch before surfacing a late
                        // registration failure.
                        patched.Add(target);
                        harmony.Patch(
                            target,
                            prefix: new HarmonyMethod(PrefixMethod, Priority.First),
                            transpiler: new HarmonyMethod(ContinuationTranspilerMethod),
                            finalizer: new HarmonyMethod(FinalizerMethod));
                        afterTargetPatched?.Invoke(i + 1, target);
                    }

                    if (!AreAllHooksInstalled(harmony, targets, bindings))
                        throw new InvalidOperationException(
                            "Harmony did not retain every required observer camera hook");
                    if (continuationRewriteFailed || nativeBodyRewriteFailed ||
                        !targets.All(rewrittenContinuations.Contains) ||
                        !storeContinuationValidated ||
                        !restoreContinuationValidated ||
                        !flyToFlagContinuationValidated ||
                        !flyBackFlagContinuationValidated)
                    {
                        throw new InvalidOperationException(
                            "Required native camera continuation write sites could not be validated");
                    }

                    installedHarmony = harmony;
                    installedOwner = owner;
                    installedTargets = targets;
                    // Harmony's bundled Mono backend exposes the original
                    // target for its generated DMD wrapper frames through
                    // this supported resolver. Keep the portable controlled
                    // dispatch path independent of Harmony's runtime detour
                    // initialization, which is not supported on CoreCLR.
                    managedCallerResolver = ResolveHarmonyManagedCaller;
                    owner.Initialize(bindings);
                    installedBindings = bindings;
                    pendingBindings = null;
                    pendingTargets = null;
                    error = string.Empty;
                    return true;
                }
                catch (Exception exception)
                {
                    for (int i = patched.Count - 1; i >= 0; i--)
                    {
                        try
                        {
                            harmony.Unpatch(patched[i], PrefixMethod);
                            harmony.Unpatch(patched[i], FinalizerMethod);
                            harmony.Unpatch(patched[i], ContinuationTranspilerMethod);
                        }
                        catch
                        {
                            // Preserve the original registration failure; a
                            // failed optional adapter must not hide it.
                        }
                    }

                    error = "observer camera hooks failed atomically: " +
                            exception.GetType().Name + ": " + exception.Message;
                    installedBindings = null;
                    installedHarmony = null;
                    installedOwner = null;
                    installedTargets = null;
                    rewrittenContinuations.Clear();
                    installedContinuationRewriteInvalidated = false;
                    pendingBindings = null;
                    pendingTargets = null;
                    return false;
                }
            }
        }

        private static bool AreAllHooksInstalled(
            Harmony harmony,
            MethodInfo[] targets,
            ObserverCameraNativeBindings bindings)
        {
            for (int i = 0; i < targets.Length; i++)
            {
                HarmonyLib.Patches patches = Harmony.GetPatchInfo(targets[i]);
                if (!HasOwnedPatch(patches?.Prefixes, harmony.Id, PrefixMethod) ||
                    !HasOwnedPatch(patches?.Finalizers, harmony.Id, FinalizerMethod))
                {
                    return false;
                }
                if (!HasOwnedPatch(
                        patches?.Transpilers,
                        harmony.Id,
                        ContinuationTranspilerMethod))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool HasOwnedPatch(
            IEnumerable<Patch> patches,
            string ownerId,
            MethodInfo patchMethod)
        {
            if (patches == null)
                return false;
            foreach (Patch patch in patches)
            {
                if (string.Equals(patch.owner, ownerId, StringComparison.Ordinal) &&
                    Equals(patch.PatchMethod, patchMethod))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool Prefix(
            MethodBase __originalMethod,
            object __instance,
            object[] __args,
            ref ObserverCameraNativePatchState __state)
        {
            ObserverCameraLeaseOwner owner = installedOwner;
            return owner == null ||
                   owner.ObserveNativeMutation(
                       __originalMethod,
                       __instance,
                       __args,
                       out __state);
        }

        private static Exception Finalizer(
            Exception __exception,
            ObserverCameraNativePatchState __state)
        {
            __state?.Owner?.CompleteNativeCall(__state, __exception);
            return __exception;
        }

        private static IEnumerable<CodeInstruction> ContinuationTranspiler(
            IEnumerable<CodeInstruction> instructions,
            ILGenerator generator,
            MethodBase __originalMethod)
        {
            List<CodeInstruction> source = instructions?.ToList() ??
                new List<CodeInstruction>();
            ObserverCameraNativeBindings bindings =
                pendingBindings ?? installedBindings;
            bool installationInProgress = pendingBindings != null;
            if (installedContinuationRewriteInvalidated)
                return source;

            MethodInfo originalTarget = __originalMethod as MethodInfo;
            int bodyTargetId = GetNativeBodyTargetId(originalTarget);
            if (bindings == null || generator == null ||
                bodyTargetId < 0 ||
                !TryRewriteNativeBody(
                    source,
                    generator,
                    originalTarget,
                    bindings,
                    bodyTargetId,
                    out IList<CodeInstruction> rewritten,
                    out int continuationId))
            {
                if (installationInProgress)
                {
                    continuationRewriteFailed = true;
                    nativeBodyRewriteFailed = true;
                }
                else
                    InvalidateInstalledContinuationAdapter();
                return source;
            }

            rewrittenContinuations.Add(originalTarget);
            if (continuationId == 0)
                storeContinuationValidated = true;
            else if (continuationId == 1)
                restoreContinuationValidated = true;
            else if (continuationId == 2)
                flyToFlagContinuationValidated = true;
            else if (continuationId == 3)
                flyBackFlagContinuationValidated = true;
            else if (continuationId >= 0)
            {
                continuationRewriteFailed = true;
                nativeBodyRewriteFailed = true;
                if (!installationInProgress)
                    InvalidateInstalledContinuationAdapter();
                return source;
            }
            return rewritten;
        }

        private static void InvalidateInstalledContinuationAdapter()
        {
            if (pendingBindings != null || installedBindings == null ||
                installedContinuationRewriteInvalidated)
            {
                continuationRewriteFailed = true;
                return;
            }

            installedContinuationRewriteInvalidated = true;
            continuationRewriteFailed = true;
            rewrittenContinuations.Clear();
            installedOwner?.DisableForInvalidNativeContinuation();
        }

        /// <summary>
        /// A read-only readiness signal for installed-image probes. It tracks
        /// successful production IL rewrites, not merely Harmony callback
        /// registration, so a later PatchAll regeneration cannot silently
        /// replace a required guard with the original body.
        /// </summary>
        internal static bool IsContinuationRewriteReady(MethodInfo target)
        {
            return target != null && installedBindings != null &&
                   !installedContinuationRewriteInvalidated &&
                   !continuationRewriteFailed &&
                   IsContinuationTarget(installedBindings, target) &&
                   rewrittenContinuations.Contains(target);
        }

        internal static bool IsNativeBodyGuardReady(MethodInfo target)
        {
            return target != null && installedBindings != null &&
                   !installedContinuationRewriteInvalidated &&
                   !continuationRewriteFailed && !nativeBodyRewriteFailed &&
                   Array.IndexOf(installedTargets ?? Array.Empty<MethodInfo>(), target) >= 0 &&
                   rewrittenContinuations.Contains(target);
        }

        private static int GetNativeBodyTargetId(MethodInfo target)
        {
            if (target == null)
                return -1;
            MethodInfo[] targets = pendingTargets ?? installedTargets;
            return targets == null ? -1 : Array.IndexOf(targets, target);
        }

        private static bool TryRewriteNativeBody(
            IList<CodeInstruction> source,
            ILGenerator generator,
            MethodInfo target,
            ObserverCameraNativeBindings bindings,
            int bodyTargetId,
            out IList<CodeInstruction> rewritten,
            out int continuationId)
        {
            rewritten = source;
            continuationId = -1;
            if (source == null || source.Count == 0 || generator == null ||
                target == null || bodyTargetId < 0 ||
                !HasSupportedNativeBodyEntryRegion(source, target, bindings))
            {
                return false;
            }

            IList<CodeInstruction> continuationRewritten = source;
            if (IsContinuationTarget(bindings, target) &&
                !TryRewriteContinuation(
                    source,
                    generator,
                    target,
                    bindings,
                    out continuationRewritten,
                    out continuationId))
            {
                return false;
            }

            return TryAddNativeBodyEntryGuard(
                continuationRewritten,
                generator,
                target,
                bindings,
                bodyTargetId,
                out rewritten);
        }

        private static bool TryAddNativeBodyEntryGuard(
            IList<CodeInstruction> source,
            ILGenerator generator,
            MethodInfo target,
            ObserverCameraNativeBindings bindings,
            int bodyTargetId,
            out IList<CodeInstruction> rewritten)
        {
            rewritten = source;
            MethodBody body = target?.GetMethodBody();
            ParameterInfo[] parameters = target?.GetParameters();
            if (source == null || source.Count == 0 || generator == null ||
                target == null || bodyTargetId < 0 || body == null ||
                !HasSupportedNativeBodyEntryRegion(source, target, bindings) ||
                parameters == null || parameters.Any(parameter =>
                    parameter.ParameterType.IsByRef ||
                    parameter.ParameterType.IsPointer ||
                    parameter.ParameterType.ContainsGenericParameters) ||
                (target.ReturnType != typeof(void) &&
                 !target.ReturnType.IsClass && !target.ReturnType.IsInterface) ||
                ShouldRunNativeBodyMethod == null ||
                ShouldRunNativeBodyMethod.ReturnType != typeof(bool) ||
                !ShouldRunNativeBodyMethod.GetParameters()
                    .Select(parameter => parameter.ParameterType)
                    .SequenceEqual(new[]
                    {
                        typeof(int),
                        typeof(object),
                        typeof(object[])
                    }))
            {
                return false;
            }

            Label allowOriginalBody = generator.DefineLabel();
            var result = new List<CodeInstruction>(source.Count + 10 +
                (parameters.Length * 4));
            result.Add(new CodeInstruction(OpCodes.Ldc_I4, bodyTargetId));

            if (target.IsStatic)
                result.Add(new CodeInstruction(OpCodes.Ldnull));
            else
                result.Add(CreateLoadArgumentInstruction(0));

            result.Add(new CodeInstruction(OpCodes.Ldc_I4, parameters.Length));
            result.Add(new CodeInstruction(OpCodes.Newarr, typeof(object)));
            for (int i = 0; i < parameters.Length; i++)
            {
                Type parameterType = parameters[i].ParameterType;
                int argumentIndex = target.IsStatic ? i : i + 1;
                result.Add(new CodeInstruction(OpCodes.Dup));
                result.Add(new CodeInstruction(OpCodes.Ldc_I4, i));
                result.Add(CreateLoadArgumentInstruction(argumentIndex));
                if (parameterType.IsValueType)
                    result.Add(new CodeInstruction(OpCodes.Box, parameterType));
                result.Add(new CodeInstruction(OpCodes.Stelem_Ref));
            }
            result.Add(new CodeInstruction(OpCodes.Call, ShouldRunNativeBodyMethod));
            result.Add(new CodeInstruction(OpCodes.Brtrue, allowOriginalBody));
            if (target.ReturnType != typeof(void))
                result.Add(new CodeInstruction(OpCodes.Ldnull));
            result.Add(new CodeInstruction(OpCodes.Ret));

            var allowOriginalEntry = new CodeInstruction(OpCodes.Nop);
            allowOriginalEntry.labels.Add(allowOriginalBody);
            result.Add(allowOriginalEntry);
            result.AddRange(source);
            rewritten = result;
            return true;
        }

        private static bool HasSupportedNativeBodyEntryRegion(
            IList<CodeInstruction> source,
            MethodInfo target,
            ObserverCameraNativeBindings bindings)
        {
            if (source == null || source.Count == 0 || target == null)
                return false;

            MethodBody body = target.GetMethodBody();
            if (body == null)
                return false;
            if (body.ExceptionHandlingClauses.Count == 0)
                return !source.Any(instruction => instruction.blocks != null &&
                    instruction.blocks.Count != 0);

            // The installed StopCinematics implementation has one exact
            // try/finally around its cinematic-target enumeration. Its first
            // instruction is outside that region, so the body-entry refusal
            // branch can safely target the original entry without branching
            // into the protected block. Do not generalize this exception
            // handling allowance to other methods or moved EH markers.
            if (bindings == null ||
                !target.Equals(bindings.GetMethod("StopCinematics")) ||
                !target.IsStatic || target.ReturnType != typeof(void) ||
                target.GetParameters().Length != 0 ||
                body.ExceptionHandlingClauses.Count != 1)
            {
                return false;
            }

            ExceptionHandlingClause clause = body.ExceptionHandlingClauses[0];
            if (clause.Flags != ExceptionHandlingClauseOptions.Finally ||
                clause.TryOffset != 11 || clause.TryLength != 32 ||
                clause.HandlerOffset != 43 || clause.HandlerLength != 14)
            {
                return false;
            }

            bool foundBegin = false;
            bool foundFinally = false;
            bool foundEnd = false;
            for (int i = 0; i < source.Count; i++)
            {
                IList<ExceptionBlock> blocks = source[i].blocks;
                if (blocks == null)
                    continue;
                if (blocks.Count == 0)
                    continue;

                ExceptionBlockType expectedType;
                if (i == 3)
                    expectedType = ExceptionBlockType.BeginExceptionBlock;
                else if (i == 14)
                    expectedType = ExceptionBlockType.BeginFinallyBlock;
                else if (i == 17)
                    expectedType = ExceptionBlockType.EndExceptionBlock;
                else
                    return false;

                if (blocks.Count != 1 || blocks[0].blockType != expectedType)
                    return false;

                if (i == 3)
                {
                    if (foundBegin)
                        return false;
                    foundBegin = true;
                }
                else if (i == 14)
                {
                    if (foundFinally)
                        return false;
                    foundFinally = true;
                }
                else
                {
                    if (foundEnd)
                        return false;
                    foundEnd = true;
                }
            }

            return foundBegin && foundFinally && foundEnd &&
                   (source[0].blocks == null || source[0].blocks.Count == 0);
        }

        private static CodeInstruction CreateLoadArgumentInstruction(int index)
        {
            switch (index)
            {
                case 0: return new CodeInstruction(OpCodes.Ldarg_0);
                case 1: return new CodeInstruction(OpCodes.Ldarg_1);
                case 2: return new CodeInstruction(OpCodes.Ldarg_2);
                case 3: return new CodeInstruction(OpCodes.Ldarg_3);
                default: return new CodeInstruction(OpCodes.Ldarg, (short)index);
            }
        }

        private static bool TryRewriteContinuation(
            IList<CodeInstruction> source,
            ILGenerator generator,
            MethodBase originalMethod,
            ObserverCameraNativeBindings bindings,
            out IList<CodeInstruction> rewritten,
            out int continuationId)
        {
            rewritten = source;
            continuationId = -1;
            MethodInfo store = bindings.GetMethod("StoreCameraTargets");
            MethodInfo restore = bindings.GetMethod("RestoreCameraTargets");
            MethodInfo target = originalMethod as MethodInfo;
            if (target == null || generator == null ||
                source.Any(instruction => instruction.blocks != null &&
                    instruction.blocks.Count != 0) ||
                target.ReturnType != typeof(void) || !target.IsStatic ||
                target.GetMethodBody()?.ExceptionHandlingClauses.Count != 0)
            {
                return false;
            }

            FieldInfo savedTargets = bindings.StoredTargetsField;
            Type cameraTargetList = typeof(List<>).MakeGenericType(
                bindings.CameraTargetType);
            bool isStore = target == store;
            bool isRestore = target == restore;
            bool isFlyTo = target == bindings.GetMethod("CameraFlyTo");
            bool isFlyBack = target == bindings.GetMethod("CameraFlyBack");
            bool isSavedTargetsWrite = isStore || isRestore;
            bool isCameraFlagWrite = isFlyTo || isFlyBack;
            FieldInfo expectedField = isSavedTargetsWrite
                ? savedTargets
                : isCameraFlagWrite
                    ? bindings.CameraFlyedToTargetField
                    : null;
            if ((!isSavedTargetsWrite && !isCameraFlagWrite) ||
                expectedField == null || !expectedField.IsStatic ||
                (isSavedTargetsWrite && expectedField.FieldType != cameraTargetList) ||
                (isCameraFlagWrite && expectedField.FieldType != typeof(bool)))
            {
                return false;
            }

            int[] stores = source.Select((instruction, index) => new
                {
                    instruction,
                    index
                })
                .Where(item => item.instruction.opcode == OpCodes.Stsfld &&
                    item.instruction.operand is FieldInfo field &&
                    field.Equals(expectedField))
                .Select(item => item.index)
                .ToArray();
            if (stores.Length != 1)
                return false;

            int storeIndex = stores[0];
            if (storeIndex == 0 || source[storeIndex].blocks.Count != 0 ||
                source[storeIndex].labels.Count != 0)
            {
                return false;
            }

            if (isSavedTargetsWrite)
            {
                if (source[storeIndex - 1].opcode != OpCodes.Newobj ||
                    !(source[storeIndex - 1].operand is ConstructorInfo constructor) ||
                    constructor.DeclaringType != cameraTargetList)
                {
                    return false;
                }

                ParameterInfo[] constructorParameters = constructor.GetParameters();
                if (isStore)
                {
                    Type expectedEnumerable = typeof(IEnumerable<>).MakeGenericType(
                        bindings.CameraTargetType);
                    if (constructorParameters.Length != 1 ||
                        constructorParameters[0].ParameterType != expectedEnumerable)
                    {
                        return false;
                    }
                    continuationId = 0;
                }
                else
                {
                    if (constructorParameters.Length != 0)
                        return false;
                    continuationId = 1;
                }
            }
            else
            {
                OpCode expectedValue = isFlyTo
                    ? OpCodes.Ldc_I4_1
                    : OpCodes.Ldc_I4_0;
                if (source[storeIndex - 1].opcode != expectedValue)
                    return false;
                continuationId = isFlyTo ? 2 : 3;
            }

            MethodInfo guard = ShouldRunContinuationMethod;
            if (guard == null || guard.ReturnType != typeof(bool) ||
                !guard.GetParameters().Select(parameter => parameter.ParameterType)
                    .SequenceEqual(new[] { typeof(int) }))
            {
                return false;
            }

            Label allowStore = generator.DefineLabel();
            var checkId = new CodeInstruction(OpCodes.Ldc_I4, continuationId);
            checkId.labels.AddRange(source[storeIndex].labels);
            source[storeIndex].labels.Clear();
            var callGuard = new CodeInstruction(OpCodes.Call, guard);
            var allowBranch = new CodeInstruction(OpCodes.Brtrue, allowStore);
            source[storeIndex].labels.Add(allowStore);

            var result = new List<CodeInstruction>(source.Count + 4);
            for (int i = 0; i < source.Count; i++)
            {
                if (i == storeIndex)
                {
                    result.Add(checkId);
                    result.Add(callGuard);
                    result.Add(allowBranch);
                    // The native value is still on the stack when the guard
                    // returns false. Discard it and return before the obsolete
                    // native assignment can overwrite a successor's snapshot
                    // or camera-fly state.
                    result.Add(new CodeInstruction(OpCodes.Pop));
                    result.Add(new CodeInstruction(OpCodes.Ret));
                }
                result.Add(source[i]);
            }

            rewritten = result;
            return true;
        }

        private static bool IsContinuationTarget(
            ObserverCameraNativeBindings bindings,
            MethodInfo target)
        {
            return bindings != null && target != null &&
                   (target == bindings.GetMethod("StoreCameraTargets") ||
                    target == bindings.GetMethod("RestoreCameraTargets") ||
                    target == bindings.GetMethod("CameraFlyTo") ||
                    target == bindings.GetMethod("CameraFlyBack"));
        }

        internal static bool ShouldRunOwnedNativeContinuation(int continuationId)
        {
            ObserverCameraLeaseOwner owner = installedOwner;
            return owner == null ||
                   owner.ShouldRunOwnedNativeContinuation(continuationId);
        }

        private static bool ShouldRunOwnedNativeBody(
            int bodyTargetId,
            object instance,
            object[] arguments)
        {
            ObserverCameraLeaseOwner owner = installedOwner;
            if (owner == null)
                return true;

            MethodInfo[] targets = installedTargets ?? pendingTargets;
            if (targets == null || bodyTargetId < 0 || bodyTargetId >= targets.Length)
            {
                owner.DisableForInvalidNativeContinuation();
                return owner.ShouldRunUnclassifiedNativeBody();
            }

            return owner.ShouldRunNativeBody(
                targets[bodyTargetId],
                instance,
                arguments);
        }

        // The dependency-free portable harness dispatches the same production
        // Harmony callbacks around controlled native boundaries. Real-Harmony
        // coverage is provided by the net46/Mono companion against these
        // unmodified production targets.
        internal static void InitializeForPortableDispatch(
            ObserverCameraLeaseOwner owner,
            ObserverCameraNativeBindings bindings)
        {
            managedCallerResolver = frame => frame?.GetMethod();
            installedOwner = owner;
            installedBindings = bindings;
            installedTargets = bindings?.AllMethods;
        }

        internal static MethodBase ResolveManagedCallerFromStackframe(
            StackFrame frame)
        {
            Func<StackFrame, MethodBase> resolver = managedCallerResolver;
            try
            {
                return resolver?.Invoke(frame) ?? frame?.GetMethod();
            }
            catch
            {
                // Stack attribution is used only to grant exact nested-call
                // permits. If Harmony cannot normalize a frame, raw identity
                // is safer than a name- or namespace-based approximation.
                return frame?.GetMethod();
            }
        }

        private static MethodBase ResolveHarmonyManagedCaller(StackFrame frame)
        {
            MethodBase method = Harmony.GetMethodFromStackframe(frame);
            if (method is MethodInfo generatedWrapper)
            {
                // Harmony 2.9's Mono DMD stack resolver returns the generated
                // wrapper itself. Map it through Harmony's registered original
                // method table so exact parent/target MethodInfo comparisons
                // remain valid without accepting wrapper names or namespaces.
                return Harmony.GetOriginalMethod(generatedWrapper) ?? method;
            }
            return method;
        }

        internal static bool DispatchPrefixForPortableTest(
            MethodBase originalMethod,
            object instance,
            object[] arguments,
            ref ObserverCameraNativePatchState state)
        {
            return Prefix(originalMethod, instance, arguments, ref state);
        }

        internal static Exception DispatchFinalizerForPortableTest(
            Exception exception,
            ObserverCameraNativePatchState state)
        {
            return Finalizer(exception, state);
        }

        internal static bool DispatchNativeBodyForPortableTest(
            MethodBase originalMethod,
            object instance,
            object[] arguments)
        {
            int targetId = GetNativeBodyTargetId(originalMethod as MethodInfo);
            return ShouldRunOwnedNativeBody(targetId, instance, arguments);
        }
    }
}
