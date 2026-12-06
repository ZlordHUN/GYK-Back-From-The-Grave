using System;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Pins the one observed native received-load closure shape. This matcher
    /// deliberately accepts only the nested type owned by the installed
    /// SaveSlotsMenuGUI; test adapters live in the boundary harness instead.
    /// </summary>
    internal sealed class NativeReceivedSaveMapTimerContract
    {
        private const BindingFlags NativeMembers = BindingFlags.Instance |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private readonly Type closureType;
        private readonly MethodInfo completionMethod;
        private readonly MethodInfo mapCallbackMethod;
        private readonly MethodInfo nextCallbackMethod;
        private readonly FieldInfo menuField;
        private readonly FieldInfo onLoadedField;
        private readonly FieldInfo mapCallbackField;
        private readonly FieldInfo nextCallbackField;
        private readonly GJTimer.VoidDelegate capturedMapCallback;
        private readonly GJTimer.VoidDelegate capturedNextCallback;

#if LOCAL_HOST_NATIVE_READ_TESTS
        // The local-host harness models the audited native closure's method and
        // field contract without pretending that a test-generated closure has
        // the game's compiler-generated type name. This seam is absent from the
        // product build and never weakens the installed-type matcher.
        internal static Func<PlatformSpecific.OnGameLoadedDelegate, object,
            NativeReceivedSaveMapTimerContract> LocalHostTestFactory;
        internal static bool? LocalHostTestInstalledClosureTypeAvailable;
#endif

        internal readonly object ClosureTarget;
        internal readonly object CapturedMenu;
        internal readonly GJCommons.VoidDelegate CapturedOnLoaded;
        internal readonly bool Supported;
        internal static bool InstalledClosureTypeAvailable
        {
            get
            {
#if LOCAL_HOST_NATIVE_READ_TESTS
                if (LocalHostTestInstalledClosureTypeAvailable.HasValue)
                    return LocalHostTestInstalledClosureTypeAvailable.Value;
                if (LocalHostTestFactory != null) return true;
#endif
                return typeof(SaveSlotsMenuGUI).GetNestedType(
                    "<>c__DisplayClass26_0", BindingFlags.NonPublic) != null;
            }
        }

        private NativeReceivedSaveMapTimerContract(Type closureType,
            MethodInfo completionMethod, MethodInfo mapCallbackMethod,
            MethodInfo nextCallbackMethod, FieldInfo menuField,
            FieldInfo onLoadedField, FieldInfo mapCallbackField,
            FieldInfo nextCallbackField, GJTimer.VoidDelegate capturedMapCallback,
            GJTimer.VoidDelegate capturedNextCallback, object closureTarget,
            object capturedMenu, GJCommons.VoidDelegate capturedOnLoaded,
            bool supported)
        {
            this.closureType = closureType;
            this.completionMethod = completionMethod;
            this.mapCallbackMethod = mapCallbackMethod;
            this.nextCallbackMethod = nextCallbackMethod;
            this.menuField = menuField;
            this.onLoadedField = onLoadedField;
            this.mapCallbackField = mapCallbackField;
            this.nextCallbackField = nextCallbackField;
            this.capturedMapCallback = capturedMapCallback;
            this.capturedNextCallback = capturedNextCallback;
            ClosureTarget = closureTarget;
            CapturedMenu = capturedMenu;
            CapturedOnLoaded = capturedOnLoaded;
            Supported = supported;
        }

        internal static NativeReceivedSaveMapTimerContract Create(
            PlatformSpecific.OnGameLoadedDelegate nativeCompletion,
            object expectedMenu)
        {
#if LOCAL_HOST_NATIVE_READ_TESTS
            Func<PlatformSpecific.OnGameLoadedDelegate, object,
                NativeReceivedSaveMapTimerContract> testFactory = LocalHostTestFactory;
            if (testFactory != null)
                return testFactory(nativeCompletion, expectedMenu);
#endif
            try
            {
                Type closure = nativeCompletion?.Method?.DeclaringType;
                Type installedClosure = typeof(SaveSlotsMenuGUI).GetNestedType(
                    "<>c__DisplayClass26_0", BindingFlags.NonPublic);
                MethodInfo completion = closure?.GetMethod(
                    "<OnLoadSlot>b__0", NativeMembers, null,
                    new[] { typeof(GameSave) }, null);
                MethodInfo map = closure?.GetMethod(
                    "<OnLoadSlot>b__4", NativeMembers, null, Type.EmptyTypes, null);
                MethodInfo next = closure?.GetMethod(
                    "<OnLoadSlot>b__5", NativeMembers, null, Type.EmptyTypes, null);
                FieldInfo menu = closure?.GetField("<>4__this", NativeMembers);
                FieldInfo onLoaded = closure?.GetField("on_loaded", NativeMembers);
                FieldInfo mapCached = closure?.GetField("<>9__4", NativeMembers);
                FieldInfo nextCached = closure?.GetField("<>9__5", NativeMembers);
                bool exactInstalledClosure = closure != null &&
                    ReferenceEquals(closure, installedClosure) && closure.IsSealed &&
                    closure.Name == "<>c__DisplayClass26_0" &&
                    Attribute.IsDefined(closure,
                        typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute));
                bool shapeValid = exactInstalledClosure &&
                    IsInstanceVoidMethod(completion, typeof(GameSave)) &&
                    IsInstanceVoidMethod(map) && IsInstanceVoidMethod(next) &&
                    menu?.FieldType == typeof(SaveSlotsMenuGUI) &&
                    onLoaded?.FieldType == typeof(GJCommons.VoidDelegate) &&
                    mapCached?.FieldType == typeof(GJTimer.VoidDelegate) &&
                    nextCached?.FieldType == typeof(GJTimer.VoidDelegate) &&
                    nativeCompletion != null && expectedMenu != null &&
                    nativeCompletion.GetInvocationList().Length == 1 &&
                    nativeCompletion.Method.Equals(completion) &&
                    nativeCompletion.Target != null;

                object target = shapeValid ? nativeCompletion.Target : null;
                object capturedMenu = shapeValid ? menu.GetValue(target) : null;
                GJCommons.VoidDelegate capturedOnLoaded = shapeValid
                    ? onLoaded.GetValue(target) as GJCommons.VoidDelegate : null;
                GJTimer.VoidDelegate capturedMap = shapeValid
                    ? mapCached.GetValue(target) as GJTimer.VoidDelegate : null;
                GJTimer.VoidDelegate capturedNext = shapeValid
                    ? nextCached.GetValue(target) as GJTimer.VoidDelegate : null;
                bool supported = shapeValid && target != null &&
                    ReferenceEquals(capturedMenu, expectedMenu) &&
                    capturedOnLoaded != null &&
                    capturedMap == null && capturedNext == null &&
                    ReferenceEquals(menu.GetValue(target), capturedMenu) &&
                    ReferenceEquals(onLoaded.GetValue(target), capturedOnLoaded);

                return new NativeReceivedSaveMapTimerContract(closure,
                    completion, map, next, menu, onLoaded, mapCached,
                    nextCached, capturedMap, capturedNext, target, capturedMenu,
                    capturedOnLoaded, supported);
            }
            catch
            {
                return new NativeReceivedSaveMapTimerContract(null, null, null,
                    null, null, null, null, null, null, null, null, null, null, false);
            }
        }

#if LOCAL_HOST_NATIVE_READ_TESTS
        internal static NativeReceivedSaveMapTimerContract CreateLocalHostTestShape(
            PlatformSpecific.OnGameLoadedDelegate nativeCompletion,
            object expectedMenu, string menuFieldName, string onLoadedFieldName,
            string mapCallbackFieldName, string nextCallbackFieldName,
            string mapCallbackMethodName, string nextCallbackMethodName)
        {
            try
            {
                Type closure = nativeCompletion?.Method?.DeclaringType;
                object target = nativeCompletion?.Target;
                FieldInfo menu = closure?.GetField(menuFieldName, NativeMembers);
                FieldInfo onLoaded = closure?.GetField(onLoadedFieldName, NativeMembers);
                FieldInfo mapCached = closure?.GetField(mapCallbackFieldName, NativeMembers);
                FieldInfo nextCached = closure?.GetField(nextCallbackFieldName, NativeMembers);
                MethodInfo completion = nativeCompletion?.Method;
                MethodInfo map = closure?.GetMethod(mapCallbackMethodName, NativeMembers,
                    null, Type.EmptyTypes, null);
                MethodInfo next = closure?.GetMethod(nextCallbackMethodName, NativeMembers,
                    null, Type.EmptyTypes, null);
                GJCommons.VoidDelegate capturedOnLoaded =
                    onLoaded?.GetValue(target) as GJCommons.VoidDelegate;
                GJTimer.VoidDelegate capturedMap =
                    mapCached?.GetValue(target) as GJTimer.VoidDelegate;
                GJTimer.VoidDelegate capturedNext =
                    nextCached?.GetValue(target) as GJTimer.VoidDelegate;
                bool supported = closure != null && target != null &&
                    nativeCompletion.GetInvocationList().Length == 1 &&
                    IsInstanceVoidMethod(completion, typeof(GameSave)) &&
                    IsInstanceVoidMethod(map) && IsInstanceVoidMethod(next) &&
                    menu?.GetValue(target) != null &&
                    ReferenceEquals(menu.GetValue(target), expectedMenu) &&
                    onLoaded?.FieldType == typeof(GJCommons.VoidDelegate) &&
                    mapCached?.FieldType == typeof(GJTimer.VoidDelegate) &&
                    nextCached?.FieldType == typeof(GJTimer.VoidDelegate) &&
                    capturedOnLoaded != null && capturedMap == null && capturedNext == null;

                return new NativeReceivedSaveMapTimerContract(closure,
                    completion, map, next, menu, onLoaded, mapCached,
                    nextCached, capturedMap, capturedNext, target,
                    menu?.GetValue(target), capturedOnLoaded, supported);
            }
            catch
            {
                return new NativeReceivedSaveMapTimerContract(null, null, null,
                    null, null, null, null, null, null, null, null, null, null, false);
            }
        }
#endif

        /// <summary>
        /// Separates ownership recognition from the mutable closure-field
        /// checks. Once this exact method/target is recognized, a refused
        /// callback must be made inert rather than sent back to vanilla.
        /// </summary>
        internal bool Recognizes(PlatformSpecific.OnGameLoadedDelegate completion,
            float seconds, GJTimer.VoidDelegate callback)
        {
            return Supported && OwnsMapCallback(completion, seconds, callback);
        }

        // Ownership recognition is deliberately available even when another
        // captured field has gone stale. A recognized native callback must be
        // made inert on refusal instead of falling back to vanilla execution.
        internal bool OwnsMapCallback(PlatformSpecific.OnGameLoadedDelegate completion,
            float seconds, GJTimer.VoidDelegate callback) =>
            closureType != null && completion != null && callback != null &&
            seconds == 0f && completion.GetInvocationList().Length == 1 &&
            callback.GetInvocationList().Length == 1 &&
            completion.Method.Equals(completionMethod) &&
            callback.Method.Equals(mapCallbackMethod) &&
            ReferenceEquals(completion.Target, ClosureTarget) &&
            ReferenceEquals(callback.Target, ClosureTarget) &&
            closureType.IsInstanceOfType(ClosureTarget);

        internal bool OwnsNextCallback(float seconds, GJTimer.VoidDelegate callback) =>
            closureType != null && callback != null && seconds == 0f &&
            callback.GetInvocationList().Length == 1 &&
            callback.Method.Equals(nextCallbackMethod) &&
            ReferenceEquals(callback.Target, ClosureTarget) &&
            closureType.IsInstanceOfType(ClosureTarget);

        internal bool IsNextSnapshotCurrent(GJTimer.VoidDelegate nextCallback)
        {
            if (!Supported || nextCallback == null) return false;
            try
            {
                return ReferenceEquals(menuField.GetValue(ClosureTarget), CapturedMenu) &&
                    ReferenceEquals(onLoadedField.GetValue(ClosureTarget), CapturedOnLoaded) &&
                    ReferenceEquals(nextCallbackField.GetValue(ClosureTarget), nextCallback) &&
                    nextCallback.Method.Equals(nextCallbackMethod) &&
                    ReferenceEquals(nextCallback.Target, ClosureTarget);
            }
            catch { return false; }
        }

        internal bool TryInspect(PlatformSpecific.OnGameLoadedDelegate completion,
            float seconds, GJTimer.VoidDelegate callback, object expectedMenu,
            out GJCommons.VoidDelegate onLoaded, out object closureTarget,
            out GJTimer.VoidDelegate nextCallback)
        {
            onLoaded = null;
            closureTarget = null;
            nextCallback = null;
            if (!Recognizes(completion, seconds, callback) ||
                !ReferenceEquals(expectedMenu, CapturedMenu))
                return false;

            try
            {
                object target = ClosureTarget;
                if (!ReferenceEquals(menuField.GetValue(target), CapturedMenu) ||
                    !ReferenceEquals(onLoadedField.GetValue(target), CapturedOnLoaded) ||
                    !ReferenceEquals(mapCallbackField.GetValue(target), callback))
                    return false;

                GJTimer.VoidDelegate next = nextCallbackField.GetValue(target)
                    as GJTimer.VoidDelegate;
                if (next != null && (!next.Method.Equals(nextCallbackMethod) ||
                    !ReferenceEquals(next.Target, target)))
                    return false;

                onLoaded = CapturedOnLoaded;
                closureTarget = target;
                nextCallback = next;
                return true;
            }
            catch
            {
                onLoaded = null;
                closureTarget = null;
                nextCallback = null;
                return false;
            }
        }

        internal bool IsInitialClosureCurrent()
        {
            if (!Supported || ClosureTarget == null)
                return false;
            try
            {
                return closureType.IsInstanceOfType(ClosureTarget) &&
                    completionMethod.Equals(ClosureTarget.GetType().GetMethod(
                        completionMethod.Name, NativeMembers, null,
                        new[] { typeof(GameSave) }, null)) &&
                    ReferenceEquals(menuField.GetValue(ClosureTarget), CapturedMenu) &&
                    ReferenceEquals(onLoadedField.GetValue(ClosureTarget), CapturedOnLoaded) &&
                    ReferenceEquals(mapCallbackField.GetValue(ClosureTarget), capturedMapCallback) &&
                    ReferenceEquals(nextCallbackField.GetValue(ClosureTarget), capturedNextCallback);
            }
            catch { return false; }
        }

        internal bool IsSnapshotCurrent(object target, object expectedMenu,
            GJCommons.VoidDelegate onLoaded, GJTimer.VoidDelegate mapCallback,
            GJTimer.VoidDelegate nextCallback)
        {
            if (!Supported || !ReferenceEquals(target, ClosureTarget) ||
                !ReferenceEquals(expectedMenu, CapturedMenu) ||
                !ReferenceEquals(onLoaded, CapturedOnLoaded) ||
                !completionMethod.Equals(target?.GetType().GetMethod(
                    completionMethod.Name, NativeMembers, null,
                    new[] { typeof(GameSave) }, null)))
                return false;
            try
            {
                GJTimer.VoidDelegate currentNext = nextCallbackField.GetValue(target)
                    as GJTimer.VoidDelegate;
                return closureType.IsInstanceOfType(target) &&
                    ReferenceEquals(menuField.GetValue(target), CapturedMenu) &&
                    ReferenceEquals(onLoadedField.GetValue(target), CapturedOnLoaded) &&
                    ReferenceEquals(mapCallbackField.GetValue(target), mapCallback) &&
                    ReferenceEquals(currentNext, nextCallback) &&
                    (currentNext == null ||
                     (currentNext.Method.Equals(nextCallbackMethod) &&
                      ReferenceEquals(currentNext.Target, target)));
            }
            catch { return false; }
        }

        private static bool IsInstanceVoidMethod(MethodInfo method,
            params Type[] parameters)
        {
            if (method == null || method.IsStatic || method.ReturnType != typeof(void))
                return false;
            ParameterInfo[] actual = method.GetParameters();
            if (actual.Length != parameters.Length)
                return false;
            for (int i = 0; i < actual.Length; i++)
                if (actual[i].ParameterType != parameters[i])
                    return false;
            return true;
        }
    }
}
