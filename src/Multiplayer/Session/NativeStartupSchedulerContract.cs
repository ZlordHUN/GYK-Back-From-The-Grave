using System;
using System.Linq.Expressions;
using System.Reflection;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Harness-only scheduler model. These delegate shapes and wrappers are
    /// useful for boundary tests but do not inspect or prove the installed
    /// game's native scheduler metadata. Product hooks use a separate runtime
    /// contract and must refuse unsupported online shapes.
    /// </summary>
    internal static class NativeStartupSchedulerContract
    {
        private static readonly MethodInfo InvokeOwnedMethod =
            typeof(NativeStartupCoordinatorModel).GetMethod("InvokeOwned",
                BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly MethodInfo InvokeOwnedPredicateMethod =
            typeof(NativeStartupCoordinatorModel).GetMethod("InvokeOwnedPredicate",
                BindingFlags.Static | BindingFlags.NonPublic);

        internal static bool HasParameterlessVoidInvoke(Type delegateType)
        {
            MethodInfo invoke = delegateType?.GetMethod("Invoke",
                BindingFlags.Instance | BindingFlags.Public);
            return typeof(Delegate).IsAssignableFrom(delegateType) &&
                invoke != null && invoke.ReturnType == typeof(void) &&
                invoke.GetParameters().Length == 0;
        }

        internal static bool HasParameterlessBooleanInvoke(Type delegateType)
        {
            MethodInfo invoke = delegateType?.GetMethod("Invoke",
                BindingFlags.Instance | BindingFlags.Public);
            return typeof(Delegate).IsAssignableFrom(delegateType) &&
                invoke != null && invoke.ReturnType == typeof(bool) &&
                invoke.GetParameters().Length == 0;
        }

        internal static bool TryMatchConditionalChecker(MethodInfo method,
            out int predicateIndex, out int progressIndex,
            out int completedIndex)
        {
            predicateIndex = progressIndex = completedIndex = -1;
            if (method == null || method.Name != "AddConditionalChecker" ||
                !method.IsStatic)
                return false;
            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length != 3 ||
                !HasParameterlessBooleanInvoke(parameters[0].ParameterType) ||
                !HasParameterlessVoidInvoke(parameters[1].ParameterType) ||
                !HasParameterlessVoidInvoke(parameters[2].ParameterType))
                return false;
            predicateIndex = 0;
            progressIndex = 1;
            completedIndex = 2;
            return true;
        }

        internal static bool TryWrapAtlasCallback(MethodInfo method,
            Delegate callback, NativeStartupReceiptModel receipt,
            out Delegate wrapped)
        {
            wrapped = callback;
            if (method == null || method.Name != "EnsureAllAtlasesLoaded" ||
                !method.IsStatic || method.ReturnType != typeof(void))
                return false;
            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length != 1 ||
                !HasParameterlessVoidInvoke(parameters[0].ParameterType))
                return false;
            return TryWrapVoid(callback, receipt, once: true, out wrapped);
        }

        internal static bool TryWrapTimerCallback(MethodInfo method,
            Delegate callback, NativeStartupReceiptModel receipt,
            out Delegate wrapped)
        {
            wrapped = callback;
            if (method == null || method.Name != "AddTimer" ||
                !method.IsStatic)
                return false;
            ParameterInfo[] parameters = method.GetParameters();
            if (parameters.Length != 2 || parameters[0].ParameterType != typeof(float) ||
                !HasParameterlessVoidInvoke(parameters[1].ParameterType))
                return false;
            return TryWrapVoid(callback, receipt, once: true, out wrapped);
        }

        internal static bool TryWrapConditionalArguments(MethodInfo method,
            object[] arguments, NativeStartupReceiptModel receipt,
            out object[] wrappedArguments)
        {
            wrappedArguments = arguments;
            if (!TryMatchConditionalChecker(method, out int predicateIndex,
                    out int progressIndex, out int completedIndex) ||
                arguments == null || arguments.Length != 3 || receipt == null)
                return false;

            var wrapped = (object[])arguments.Clone();
            if (!(arguments[predicateIndex] is Delegate predicate) ||
                !(arguments[progressIndex] is Delegate progress) ||
                !(arguments[completedIndex] is Delegate completed) ||
                !TryWrapPredicate(predicate, receipt, out Delegate wrappedPredicate) ||
                !TryWrapVoid(progress, receipt, once: false, out Delegate wrappedProgress) ||
                !TryWrapVoid(completed, receipt, once: true, out Delegate wrappedCompleted))
                return false;
            wrapped[predicateIndex] = wrappedPredicate;
            wrapped[progressIndex] = wrappedProgress;
            wrapped[completedIndex] = wrappedCompleted;
            wrappedArguments = wrapped;
            return true;
        }

        private static bool TryWrapVoid(Delegate callback,
            NativeStartupReceiptModel receipt, bool once, out Delegate wrapped)
        {
            wrapped = callback;
            if (callback == null || receipt == null ||
                !HasParameterlessVoidInvoke(callback.GetType()) ||
                InvokeOwnedMethod == null)
                return false;

            var parameters = new ParameterExpression[0];
            Expression invoke = Expression.Invoke(
                Expression.Constant(callback, callback.GetType()));
            Action original = Expression.Lambda<Action>(invoke, parameters).Compile();
            var onceGate = once ? (object)new NativeStartupModelOnceGate() : null;
            Expression body = Expression.Call(InvokeOwnedMethod,
                Expression.Constant(receipt),
                Expression.Constant(callback.Method, typeof(MethodBase)),
                Expression.Constant(original),
                Expression.Constant(once),
                Expression.Constant(onceGate, typeof(object)));
            wrapped = Expression.Lambda(callback.GetType(), body, parameters).Compile();
            return true;
        }

        private static bool TryWrapPredicate(Delegate predicate,
            NativeStartupReceiptModel receipt, out Delegate wrapped)
        {
            wrapped = predicate;
            if (predicate == null || receipt == null ||
                !HasParameterlessBooleanInvoke(predicate.GetType()) ||
                InvokeOwnedPredicateMethod == null)
                return false;

            var parameters = new ParameterExpression[0];
            Expression invoke = Expression.Invoke(
                Expression.Constant(predicate, predicate.GetType()));
            Func<bool> original = Expression.Lambda<Func<bool>>(invoke,
                parameters).Compile();
            Expression body = Expression.Call(InvokeOwnedPredicateMethod,
                Expression.Constant(receipt),
                Expression.Constant(predicate.Method, typeof(MethodBase)),
                Expression.Constant(original));
            wrapped = Expression.Lambda(predicate.GetType(), body, parameters).Compile();
            return true;
        }
    }
}
