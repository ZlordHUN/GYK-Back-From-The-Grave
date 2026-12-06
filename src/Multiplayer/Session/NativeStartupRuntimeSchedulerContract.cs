using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Runtime matcher for the narrow native scheduler APIs used by
    /// StartPlayingGame. Unsupported signatures are refused for an admitted
    /// typed startup; the legacy offline path is never wrapped.
    /// </summary>
    internal static class NativeStartupRuntimeSchedulerContract
    {
        private sealed class IntroCallbackBinding
        {
            internal readonly JoinerProfileManager Owner;
            internal readonly object Receipt;
            internal readonly MethodInfo NativeCallback;

            internal IntroCallbackBinding(JoinerProfileManager owner,
                object receipt, MethodInfo nativeCallback)
            {
                Owner = owner;
                Receipt = receipt;
                NativeCallback = nativeCallback;
            }
        }

        private static readonly ConditionalWeakTable<Action,
            IntroCallbackBinding> OwnedIntroCallbacks =
                new ConditionalWeakTable<Action, IntroCallbackBinding>();
        private static readonly MethodInfo InvokeOwnedMethod =
            typeof(NativeStartupRuntimeSchedulerContract).GetMethod(
                nameof(InvokeVoid), BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly MethodInfo InvokePredicateMethod =
            typeof(NativeStartupRuntimeSchedulerContract).GetMethod(
                nameof(InvokePredicate), BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly MethodInfo MethodBaseFromHandleMethod =
            typeof(MethodBase).GetMethod(nameof(MethodBase.GetMethodFromHandle),
                new[] { typeof(RuntimeMethodHandle) });
        private static readonly MethodInfo NativeConditionalChecker =
            typeof(GJTimer).GetMethods(BindingFlags.Static | BindingFlags.Public |
                    BindingFlags.NonPublic)
                .SingleOrDefault(IsNativeConditionalChecker);
        private static readonly OpCode[] OneByteOpCodes = new OpCode[0x100];
        private static readonly OpCode[] TwoByteOpCodes = new OpCode[0x100];
        [ThreadStatic]
        private static NativeSchedulerTargetEntry currentNativeSchedulerTarget;
        [ThreadStatic]
        private static FreshHostNativeCallbackContinuation
            currentFreshHostNativeCallback;

        private sealed class NativeSchedulerTargetEntry : IDisposable
        {
            internal readonly NativeSchedulerTargetEntry Parent;
            internal bool Consumed;

            internal NativeSchedulerTargetEntry(NativeSchedulerTargetEntry parent)
            { Parent = parent; }

            public void Dispose()
            {
                if (ReferenceEquals(currentNativeSchedulerTarget, this))
                    currentNativeSchedulerTarget = Parent;
            }
        }

        internal sealed class FreshHostNativeCallbackContinuation : IDisposable
        {
            private readonly FreshHostNativeCallbackContinuation parent;
            private readonly GameLoadSync owner;
            private readonly object exactStage;
            private readonly Delegate exactCallback;
            private readonly Func<bool> isCurrent;
            private int invalidated;
            private int disposed;

            internal FreshHostNativeCallbackContinuation(
                FreshHostNativeCallbackContinuation parent,
                GameLoadSync owner, object exactStage, Delegate exactCallback,
                Func<bool> isCurrent)
            {
                this.parent = parent;
                this.owner = owner;
                this.exactStage = exactStage;
                this.exactCallback = exactCallback;
                this.isCurrent = isCurrent;
            }

            internal bool WasInvalidated =>
                Volatile.Read(ref invalidated) != 0;

            internal bool CanContinue()
            {
                if (WasInvalidated || Volatile.Read(ref disposed) != 0 ||
                    owner == null || exactStage == null || exactCallback == null ||
                    !ReferenceEquals(GameLoadSync.Instance, owner))
                    return false;
                if (isCurrent()) return true;
                Interlocked.Exchange(ref invalidated, 1);
                return false;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0) return;
                if (ReferenceEquals(currentFreshHostNativeCallback, this))
                    currentFreshHostNativeCallback = parent;
                else
                    Interlocked.Exchange(ref invalidated, 1);
            }
        }

        internal static FreshHostNativeCallbackContinuation
            EnterFreshHostNativeCallbackContinuation(
                GameLoadSync owner, object exactStage, Delegate exactCallback,
                Func<bool> isCurrent)
        {
            if (owner == null || exactStage == null || exactCallback == null ||
                isCurrent == null || !ReferenceEquals(GameLoadSync.Instance, owner))
                return null;
            var continuation = new FreshHostNativeCallbackContinuation(
                currentFreshHostNativeCallback, owner, exactStage,
                exactCallback, isCurrent);
            currentFreshHostNativeCallback = continuation;
            return continuation;
        }

        /// <summary>
        /// The source-linked scheduler doubles use this one-shot marker to
        /// distinguish the adapter's call into the native API from a direct
        /// scheduler call made by a callback that the API invokes synchronously.
        /// In the game, Harmony's callsite rewrite makes that distinction in IL.
        /// </summary>
        internal static IDisposable EnterNativeSchedulerTarget()
        {
            var entry = new NativeSchedulerTargetEntry(currentNativeSchedulerTarget);
            currentNativeSchedulerTarget = entry;
            return entry;
        }

        internal static bool TryConsumeNativeSchedulerTargetEntry()
        {
            NativeSchedulerTargetEntry entry = currentNativeSchedulerTarget;
            if (entry == null || entry.Consumed) return false;
            entry.Consumed = true;
            return true;
        }

        static NativeStartupRuntimeSchedulerContract()
        {
            foreach (FieldInfo field in typeof(OpCodes).GetFields(
                         BindingFlags.Public | BindingFlags.Static))
            {
                if (!(field.GetValue(null) is OpCode opCode)) continue;
                ushort value = unchecked((ushort)opCode.Value);
                if (value < 0x100) OneByteOpCodes[value] = opCode;
                else if ((value & 0xff00) == 0xfe00)
                    TwoByteOpCodes[value & 0xff] = opCode;
            }
        }

        internal static bool HasRequiredNativeShapes(out string reason)
        {
            reason = "";
            if (!NativeStartupPrewarmOwnership
                    .HasRequiredNativeMetadata(out reason))
                return false;
            MethodInfo atlas = typeof(EasySpriteCollectionManager).GetMethod(
                "EnsureAllAtlasesLoaded", BindingFlags.Static | BindingFlags.Public |
                BindingFlags.NonPublic, null, new[] { typeof(Action) }, null);
            if (atlas == null || atlas.ReturnType != typeof(void))
                return RefuseShape("atlas completion delegate", out reason);

            MethodInfo timer = typeof(GJTimer).GetMethod("AddTimer",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null, new[] { typeof(float), typeof(GJTimer.VoidDelegate) }, null);
            if (timer == null || timer.ReturnType != typeof(GJTimer))
                return RefuseShape("timer callback delegate", out reason);

            MethodInfo[] conditional = typeof(GJTimer).GetMethods(
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(IsNativeConditionalChecker).ToArray();
            if (conditional.Length != 1)
                return RefuseShape("conditional checker GJTimer return and delegate signatures", out reason);

            MethodInfo intro = typeof(Intro).GetMethod("ShowIntro",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null, new[] { typeof(Action), typeof(bool), typeof(bool) }, null);
            if (intro == null || intro.ReturnType != typeof(void))
                return RefuseShape("Intro completion delegate", out reason);

            MethodInfo hide = typeof(LoadingGUI).GetMethod("Hide",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null, new[] { typeof(GJCommons.VoidDelegate) }, null);
            MethodInfo lateSaveFixer = typeof(GameSave).GetMethod("LateSaveFixer",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null);
            MethodInfo showBlackBackground = typeof(LoadingGUI).GetMethod(
                "ShowBlackBackground", BindingFlags.Static | BindingFlags.Public |
                BindingFlags.NonPublic, null, new[] { typeof(bool), typeof(bool) }, null);
            MethodInfo changeAlpha = typeof(NGUIExtensionMethods).GetMethod(
                "ChangeAlpha", BindingFlags.Static | BindingFlags.Public |
                BindingFlags.NonPublic);
            if (hide == null || lateSaveFixer == null || changeAlpha == null ||
                NativeConditionalChecker == null || showBlackBackground == null ||
                changeAlpha.ReturnType != typeof(void) ||
                !CallsNativeMethod(hide, "AddTimer", typeof(GJTimer)) ||
                !CallsNativeMethod(lateSaveFixer, "AddTimer", typeof(GJTimer)) ||
                !CallsNativeMethod(showBlackBackground, "SetActive",
                    typeof(UnityEngine.GameObject)) ||
                !CallsNativeMethod(showBlackBackground, "set_alpha") ||
                !CallsNativeMethod(showBlackBackground, "ChangeAlpha",
                    typeof(NGUIExtensionMethods)) ||
                !EnumerateMethods(typeof(LoadingGUI)).Any(IsLoadingGuiHideTimerCallback) ||
                !EnumerateMethods(typeof(LoadingGUI)).Any(IsLoadingGuiHideTweenCompletion) ||
                !EnumerateMethods(typeof(GameSave)).Any(IsLateSaveFixerTimerCallback))
                return RefuseShape("native LoadingGUI/LateSaveFixer descendant callbacks", out reason);

            MethodInfo spawnPlayer = FindPlayerMethod("SpawnPlayer");
            MethodInfo resetPlayerPosition = FindPlayerMethod("ResetPlayerPosition");
            MethodInfo initLocalPlayer = FindPlayerMethod("InitLocalPlayer");
            if (spawnPlayer == null || resetPlayerPosition == null ||
                initLocalPlayer == null ||
                !CallsNativeMethod(spawnPlayer, "Instantiate", typeof(UnityEngine.Object)) ||
                !CallsNativeMethod(spawnPlayer, "ResetPlayerPosition", typeof(PlayerComponent)) ||
                !CallsNativeMethod(spawnPlayer, "InitLocalPlayer", typeof(PlayerComponent)) ||
                !CallsNativeMethod(spawnPlayer, "RestoreSavedInventory") ||
                !CallsNativeMethod(resetPlayerPosition, "Log", typeof(UnityEngine.Debug)) ||
                !CallsNativeMethod(initLocalPlayer, "ResetPlayerPosition", typeof(PlayerComponent)) ||
                !CallsNativeMethod(initLocalPlayer, "InitAllComponents"))
                return RefuseShape("native local-player spawn mutation stages", out reason);

            MethodInfo start = typeof(SaveSlotsMenuGUI).GetMethod(
                "StartPlayingGame", BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            MethodInfo[] callbacks = EnumerateStartupMethods().ToArray();
            if (start == null || !CallsNativeMethod(start, "EnsureAllAtlasesLoaded") ||
                !callbacks.Any(method => CallsNativeMethod(method, "AddTimer")) ||
                !callbacks.Any(method => CallsNativeMethod(method, "AddConditionalChecker")) ||
                !callbacks.Any(method => CallsNativeMethod(method, "ShowIntro")) ||
                !callbacks.Any(method => CallsNativeMethod(method, "Hide",
                    typeof(LoadingGUI))) ||
                !callbacks.Any(method => CallsNativeMethod(method, "ScanMap",
                    typeof(GameAwakenerEngine))) ||
                !callbacks.Any(method => CallsNativeMethod(method, "PreWarm",
                    typeof(GameAwakenerEngine))) ||
                !callbacks.Any(IsNativeStartupSpawnCallSite) ||
                !callbacks.Any(method => CallsNativeMethod(method, "LateSaveFixer") &&
                    CallsNativeMethod(method, "GlobalEventsCheck")) ||
                !callbacks.Any(method => IsNativeStartupBlackBackgroundCallback(
                    0.1f, method)) ||
                !CallsNativeMethod(typeof(GameAwakenerEngine).GetMethod("Update",
                        BindingFlags.Instance | BindingFlags.Public |
                        BindingFlags.NonPublic), "Restore", typeof(SimplifiedObject)))
                return RefuseShape("StartPlayingGame descendant call graph", out reason);
            return true;
        }

        internal static IEnumerable<MethodInfo> EnumerateStartupMethods()
        {
            var pending = new Stack<Type>(typeof(SaveSlotsMenuGUI).GetNestedTypes(
                BindingFlags.Public | BindingFlags.NonPublic));
            while (pending.Count > 0)
            {
                Type type = pending.Pop();
                foreach (Type nested in type.GetNestedTypes(
                             BindingFlags.Public | BindingFlags.NonPublic))
                    pending.Push(nested);
                foreach (MethodInfo method in type.GetMethods(
                             BindingFlags.Instance | BindingFlags.Static |
                             BindingFlags.Public | BindingFlags.NonPublic |
                             BindingFlags.DeclaredOnly))
                    if (method.GetMethodBody() != null &&
                        IsNativeStartupCallback(method))
                        yield return method;
            }
            foreach (MethodInfo method in typeof(SaveSlotsMenuGUI).GetMethods(
                         BindingFlags.Instance | BindingFlags.Static |
                         BindingFlags.Public | BindingFlags.NonPublic |
                         BindingFlags.DeclaredOnly))
                if (method.GetMethodBody() != null &&
                    IsNativeStartupCallback(method))
                    yield return method;
        }

        internal static bool IsNativeStartupSpawnCallSite(MethodInfo method) =>
            method != null && method.ReturnType == typeof(void) &&
            IsNativeStartupCallback(method) &&
            CallsNativeMethod(method, "SpawnPlayer", typeof(PlayerComponent));

        internal static bool IsNativeStartupBoundaryMethod(MethodInfo method)
        {
            if (method == null) return false;
            if (method.DeclaringType == typeof(EasySpriteCollectionManager) &&
                method.Name == "EnsureAllAtlasesLoaded") return true;
            if (method.DeclaringType == typeof(GJTimer) &&
                (method.Name == "AddTimer" || method.Name == "AddConditionalChecker"))
                return true;
            if (method.DeclaringType == typeof(Intro) && method.Name == "ShowIntro")
                return true;
            if (method.DeclaringType == typeof(LoadingGUI) &&
                (method.Name == "Hide" || method.Name == "ShowBlackBackground"))
                return true;
            if (method.DeclaringType == typeof(GameSave) &&
                method.Name == "LateSaveFixer") return true;
            if (method.DeclaringType == typeof(NGUIExtensionMethods) &&
                method.Name == "ChangeAlpha") return true;
            // LoadingGUI.Hide invokes user completion code and then rereads
            // the static _me root to deactivate its UI object. Fence directly
            // after TryInvoke so a callback that replaces the loading screen
            // cannot let the old tween deactivate the successor.
            if (method.DeclaringType == typeof(GJCommons) &&
                method.Name == "TryInvoke") return true;
            return method.DeclaringType == typeof(PlayerComponent) &&
                (method.Name == "SpawnPlayer" ||
                 method.Name == "ResetPlayerPosition" ||
                 method.Name == "InitLocalPlayer");
        }

        internal static bool TryRewriteSchedulerCallsites(
            IList<CodeInstruction> original, MethodBase owner,
            out IList<CodeInstruction> rewritten)
        {
            rewritten = original;
            if (original == null || owner == null) return false;
            if (!IsDirectSchedulerOwner(owner)) return true;

            MethodInfo scheduleTimer = typeof(NativeStartupRuntimeSchedulerContract)
                .GetMethod(nameof(ScheduleStartupTimer), BindingFlags.Static |
                    BindingFlags.NonPublic);
            MethodInfo scheduleConditional = typeof(NativeStartupRuntimeSchedulerContract)
                .GetMethod(nameof(ScheduleStartupConditional), BindingFlags.Static |
                    BindingFlags.NonPublic);
            MethodInfo scheduleTween = typeof(NativeStartupRuntimeSchedulerContract)
                .GetMethod(nameof(ScheduleStartupTween), BindingFlags.Static |
                    BindingFlags.NonPublic);
            if (scheduleTimer == null || scheduleConditional == null ||
                scheduleTween == null || MethodBaseFromHandleMethod == null)
                return false;

            // Harmony's convenience Clone is not required to preserve labels
            // and exception markers across every supported version. The
            // emitted early-return branch label is part of the control-flow
            // contract, so copy both metadata collections explicitly.
            var result = original.Select(instruction =>
            {
                var clone = new CodeInstruction(instruction.opcode,
                    instruction.operand);
                clone.labels.AddRange(instruction.labels);
                clone.blocks.AddRange(instruction.blocks);
                return clone;
            }).ToList();
            bool changed = false;
            for (int i = 0; i < result.Count; i++)
            {
                CodeInstruction instruction = result[i];
                if (!(instruction.operand is MethodInfo called) ||
                    (instruction.opcode != OpCodes.Call &&
                     instruction.opcode != OpCodes.Callvirt))
                    continue;

                MethodInfo adapter = IsNativeTimerMethod(called)
                    ? scheduleTimer
                    : IsNativeConditionalMethod(called)
                        ? scheduleConditional
                        : IsNativeChangeAlphaMethod(called)
                            ? scheduleTween
                            : null;
                if (adapter == null) continue;
                if (!(owner is MethodInfo ownerMethod)) return false;

                var loadOwner = new CodeInstruction(OpCodes.Ldtoken, ownerMethod);
                loadOwner.labels.AddRange(instruction.labels);
                loadOwner.blocks.AddRange(instruction.blocks);
                instruction.labels.Clear();
                instruction.blocks.Clear();
                instruction.opcode = OpCodes.Call;
                instruction.operand = adapter;
                result.Insert(i, loadOwner);
                result.Insert(i + 1, new CodeInstruction(OpCodes.Call,
                    MethodBaseFromHandleMethod));
                i += 2;
                changed = true;
            }
            if (changed) rewritten = result;
            return true;
        }

        private static bool IsDirectSchedulerOwner(MethodBase owner) =>
            IsNativeStartupContinuationMethod(owner) ||
            owner?.DeclaringType == typeof(LoadingGUI) && owner.Name == "Hide" ||
            owner?.DeclaringType == typeof(GameSave) &&
                owner.Name == "LateSaveFixer" ||
            owner?.DeclaringType == typeof(LoadingGUI) &&
                owner.Name == "ShowBlackBackground" ||
            IsLoadingGuiHideTimerCallback(owner as MethodInfo);

        private static bool IsNativeTimerMethod(MethodInfo method) =>
            method?.DeclaringType == typeof(GJTimer) && method.Name == "AddTimer" &&
            method.IsStatic && method.ReturnType == typeof(GJTimer) &&
            method.GetParameters().Select(parameter => parameter.ParameterType)
                .SequenceEqual(new[] { typeof(float), typeof(GJTimer.VoidDelegate) });

        private static bool IsNativeConditionalMethod(MethodInfo method) =>
            method != null && method == NativeConditionalChecker;

        private static bool IsNativeChangeAlphaMethod(MethodInfo method) =>
            method?.DeclaringType == typeof(NGUIExtensionMethods) &&
            method.Name == "ChangeAlpha" && method.IsStatic &&
            method.ReturnType == typeof(void) &&
            method.GetParameters().Select(parameter => parameter.ParameterType)
                .SequenceEqual(new[] { typeof(UIRect), typeof(float), typeof(float),
                    typeof(float), typeof(GJCommons.VoidDelegate), typeof(float),
                    typeof(bool) });

        internal static MethodInfo FindPlayerMethod(string name) =>
            typeof(PlayerComponent).GetMethods(BindingFlags.Instance |
                    BindingFlags.Static | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .SingleOrDefault(method => method.Name == name);

        internal static bool HasNativeStartupFenceCallsite(MethodInfo method)
        {
            if (method == null || !IsNativeStartupCallback(method)) return false;
            return HasMethodCall(method, called =>
                called is MethodInfo target &&
                (IsNativeStartupBoundaryMethod(target) ||
                 IsNativeStartupTailFence(target)));
        }

        internal static bool IsNativeStartupTailFence(MethodInfo method) =>
            method?.DeclaringType == typeof(GameSave) &&
            (method.Name == "LateSaveFixer" || method.Name == "GlobalEventsCheck");

        internal static bool CanContinueAfterNativeStartupBoundary()
        {
            FreshHostNativeCallbackContinuation freshHostCallback =
                currentFreshHostNativeCallback;
            if (freshHostCallback != null &&
                !freshHostCallback.CanContinue())
                return false;
            return NativeStartupRuntimeCoordinator
                .IsCurrentNativeStartupContinuation();
        }

        /// <summary>
        /// Called only from a direct timer callsite rewritten in the owning
        /// native method. Transitive WorldMap/Flow timers never enter this
        /// adapter and keep their native scheduler and ownership behavior.
        /// </summary>
        internal static GJTimer ScheduleStartupTimer(float seconds,
            GJTimer.VoidDelegate callback, MethodBase directCallsite)
        {
            if (callback == null || directCallsite == null)
                return InvokeNativeTimer(seconds, callback);

            if (IsNativeHelperSchedulerMethod(directCallsite))
            {
                // The callsite may be inside a native helper that also queues
                // ordinary world-object work. Classify that callback before
                // consulting an ambient helper token: an old frame must not
                // suppress a normal .01/.5 WorldMap timer.
                if (!IsOwnedTimerAtSchedulerSite(directCallsite,
                        callback.Method))
                    return InvokeNativeTimer(seconds, callback);
                if (!NativeStartupRuntimeCoordinator.TryGetCapturedHelperToken(
                        out NativeStartupHelperToken helper,
                        out bool allowCompleted) ||
                    !IsMatchingHelperScheduler(helper, directCallsite))
                    return InvokeNativeTimer(seconds, callback);
                if (!helper.IsCurrent(allowCompleted))
                {
                    helper.Owner.RetireNativeStartupReceipt(helper.Receipt);
                    return null;
                }
                if (NativeStartupRuntimeCoordinator.TryGetCurrent(
                        out JoinerProfileManager helperOwner,
                        out object helperReceipt, out _) &&
                    TryWrapOwnedHelperTimer(NativeTimerMethod, seconds, callback,
                        helperOwner, helperReceipt, directCallsite,
                        out GJTimer.VoidDelegate helperWrapped, out _, out _, out _))
                    return InvokeNativeTimer(seconds, helperWrapped);

                if (IsOwnedHelperTimerCallback(helper.Kind, callback.Method))
                {
                    helper.Owner.RetireNativeStartupReceipt(helper.Receipt);
                    return null;
                }
                return InvokeNativeTimer(seconds, callback);
            }

            if (!IsNativeStartupContinuationMethod(directCallsite))
                return InvokeNativeTimer(seconds, callback);
            bool nativeStartupCallback = IsNativeStartupCallback(callback.Method);
            bool ownedBackgroundCallback = IsNativeStartupBlackBackgroundCallback(
                seconds, callback.Method);
            if (!nativeStartupCallback && !ownedBackgroundCallback)
                return InvokeNativeTimer(seconds, callback);
            if (!NativeStartupRuntimeCoordinator.HasActiveFrame)
            {
                // Fresh H2 new-game hosts have no typed startup receipt. The
                // exact held Intro callback may still schedule the native
                // 0.05-second tail, whose admitted callback returns only after
                // LateSaveFixer and GlobalEventsCheck. Let the released-world
                // owner wrap that one exact callsite and callback.
                GameLoadSync loadSync = GameLoadSync.Instance;
                if (nativeStartupCallback && loadSync != null &&
                    IsNativeStartupTailTimer(seconds, callback.Method))
                {
                    if (loadSync.TryWrapFreshNativeWorldEntryTail(directCallsite,
                            seconds, callback,
                            out GJTimer.VoidDelegate freshTail))
                    {
                        if (freshTail == null || ReferenceEquals(freshTail, callback))
                        {
                            loadSync.CancelFreshNativeWorldEntryTailSchedule(
                                freshTail);
                            return null;
                        }
                        try { return InvokeNativeTimer(seconds, freshTail); }
                        catch
                        {
                            loadSync.CancelFreshNativeWorldEntryTailSchedule(
                                freshTail);
                            throw;
                        }
                    }
                }
                return InvokeNativeTimer(seconds, callback);
            }
            if (!NativeStartupRuntimeCoordinator.TryGetCurrent(
                    out JoinerProfileManager owner, out object receipt,
                    out MethodBase scopeMethod))
                return null;
            if (!IsNativeStartupContinuationMethod(scopeMethod))
                return InvokeNativeTimer(seconds, callback);

            if (TryWrapOwnedHelperTimer(NativeTimerMethod, seconds, callback,
                    owner, receipt, directCallsite,
                    out GJTimer.VoidDelegate helperCallback, out _, out _, out _))
                return InvokeNativeTimer(seconds, helperCallback);

            if (IsNativeStartupCallback(callback.Method))
            {
                object[] arguments = { seconds, callback };
                if (TryWrapTimerCallback(NativeTimerMethod, arguments, owner,
                        receipt, out _))
                    return InvokeNativeTimer(seconds,
                        (GJTimer.VoidDelegate)arguments[1]);

                owner.RetireNativeStartupReceipt(receipt);
                return null;
            }

            // A callback without the native startup closure identity is
            // ordinary work, even when its direct scheduler instruction is
            // reached while another startup frame is on the stack.
            return InvokeNativeTimer(seconds, callback);
        }

        internal static GJTimer ScheduleStartupConditional(Delegate predicate,
            Delegate progress, Delegate completed, MethodBase directCallsite)
        {
            if (NativeConditionalChecker == null) return null;
            if (directCallsite == null)
                return InvokeNativeConditional(predicate, progress, completed);
            bool ownedStartupCallbacks =
                IsNativeStartupCallback(predicate?.Method) &&
                IsNativeStartupCallback(progress?.Method) &&
                IsNativeStartupCallback(completed?.Method);
            if (!ownedStartupCallbacks)
            {
                return InvokeNativeConditional(predicate, progress, completed);
            }
            object[] arguments = { predicate, progress, completed };
            if (IsNativeStartupContinuationMethod(directCallsite) &&
                NativeStartupRuntimeCoordinator.HasActiveFrame)
            {
                if (!NativeStartupRuntimeCoordinator.TryGetCurrent(
                        out JoinerProfileManager owner, out object receipt,
                        out MethodBase scopeMethod))
                    return null;
                if (IsNativeStartupContinuationMethod(scopeMethod) &&
                    IsNativeStartupCallback(predicate?.Method) &&
                    IsNativeStartupCallback(progress?.Method) &&
                    IsNativeStartupCallback(completed?.Method))
                {
                    if (!TryWrapConditionalCallbacks(NativeConditionalChecker,
                            arguments, owner, receipt))
                    {
                        owner.RetireNativeStartupReceipt(receipt);
                        return null;
                    }
                }
            }
            using (NativeStartupRuntimeCoordinator.EnterNativeSchedulerCall())
                return InvokeNativeConditional((Delegate)arguments[0],
                    (Delegate)arguments[1], (Delegate)arguments[2]);
        }

        internal static void ScheduleStartupTween(UIRect rect, float from,
            float to, float duration, GJCommons.VoidDelegate completion,
            float delay, bool applyFromBeforeDelay, MethodBase directCallsite)
        {
            // Only two native sites own a delayed loading-UI completion. Other
            // tweens remain ordinary even when scheduled beneath a startup
            // frame that has since gone stale.
            if (!IsOwnedTweenAtSchedulerSite(directCallsite,
                    completion?.Method))
            {
                InvokeNativeTween(rect, from, to, duration, completion, delay,
                    applyFromBeforeDelay);
                return;
            }
            if (!NativeStartupRuntimeCoordinator.TryGetCapturedHelperToken(
                    out NativeStartupHelperToken token, out bool allowCompleted) ||
                !IsHelperTweenSchedulerMethod(directCallsite, token.Kind))
            {
                InvokeNativeTween(rect, from, to, duration, completion, delay,
                    applyFromBeforeDelay);
                return;
            }
            if (!token.IsCurrent(allowCompleted))
            {
                token.Owner.RetireNativeStartupReceipt(token.Receipt);
                return;
            }
            object[] arguments = { rect, from, to, duration, completion,
                delay, applyFromBeforeDelay };
            if (!TryWrapHelperTweenCallback(NativeChangeAlphaMethod, arguments,
                    token))
            {
                if (IsOwnedHelperTweenCallback(token.Kind,
                        completion?.Method))
                {
                    token.Owner.RetireNativeStartupReceipt(token.Receipt);
                    return;
                }
                InvokeNativeTween(rect, from, to, duration, completion, delay,
                    applyFromBeforeDelay);
                return;
            }
            InvokeNativeTween(rect, from, to, duration,
                (GJCommons.VoidDelegate)arguments[4], delay,
                applyFromBeforeDelay);
        }

        private static GJTimer InvokeNativeTimer(float seconds,
            GJTimer.VoidDelegate callback)
        {
            using (NativeStartupRuntimeCoordinator.EnterNativeSchedulerCall())
            using (EnterNativeSchedulerTarget())
                return GJTimer.AddTimer(seconds, callback);
        }

        private static void InvokeNativeTween(UIRect rect, float from, float to,
            float duration, GJCommons.VoidDelegate completion, float delay,
            bool applyFromBeforeDelay)
        {
            using (NativeStartupRuntimeCoordinator.EnterNativeSchedulerCall())
            using (EnterNativeSchedulerTarget())
                NGUIExtensionMethods.ChangeAlpha(rect, from, to, duration,
                    completion, delay, applyFromBeforeDelay);
        }

        private static readonly MethodInfo NativeTimerMethod =
            typeof(GJTimer).GetMethod("AddTimer", BindingFlags.Static |
                BindingFlags.Public | BindingFlags.NonPublic, null,
                new[] { typeof(float), typeof(GJTimer.VoidDelegate) }, null);
        private static readonly MethodInfo NativeChangeAlphaMethod =
            typeof(NGUIExtensionMethods).GetMethod("ChangeAlpha",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

        internal static bool IsNativeConditionalChecker(MethodInfo method)
        {
            if (method == null || method.DeclaringType != typeof(GJTimer) ||
                method.Name != "AddConditionalChecker" ||
                !method.IsStatic || method.ReturnType != typeof(GJTimer))
                return false;
            ParameterInfo[] parameters = method.GetParameters();
            return parameters.Length == 3 &&
                parameters[0].ParameterType == typeof(GJTimer.BoolDelegate) &&
                parameters[1].ParameterType == typeof(GJTimer.VoidDelegate) &&
                parameters[2].ParameterType == typeof(GJTimer.VoidDelegate) &&
                IsBooleanDelegate(parameters[0].ParameterType, Type.EmptyTypes) &&
                IsVoidDelegate(parameters[1].ParameterType, Type.EmptyTypes) &&
                IsVoidDelegate(parameters[2].ParameterType, Type.EmptyTypes);
        }

        private sealed class ConditionalSchedulerInvoker
        {
            internal static readonly Func<Delegate, Delegate, Delegate, GJTimer> Invoke =
                Build();

            private static Func<Delegate, Delegate, Delegate, GJTimer> Build()
            {
                if (NativeConditionalChecker == null) return null;
                var predicate = System.Linq.Expressions.Expression.Parameter(
                    typeof(Delegate), "predicate");
                var progress = System.Linq.Expressions.Expression.Parameter(
                    typeof(Delegate), "progress");
                var completed = System.Linq.Expressions.Expression.Parameter(
                    typeof(Delegate), "completed");
                var parameters = NativeConditionalChecker.GetParameters();
                var call = System.Linq.Expressions.Expression.Call(
                    NativeConditionalChecker,
                    System.Linq.Expressions.Expression.Convert(predicate,
                        parameters[0].ParameterType),
                    System.Linq.Expressions.Expression.Convert(progress,
                        parameters[1].ParameterType),
                    System.Linq.Expressions.Expression.Convert(completed,
                        parameters[2].ParameterType));
                return System.Linq.Expressions.Expression.Lambda<
                    Func<Delegate, Delegate, Delegate, GJTimer>>(call, predicate,
                    progress, completed).Compile();
            }
        }

        private static GJTimer InvokeNativeConditional(Delegate predicate,
            Delegate progress, Delegate completed)
        {
            using (EnterNativeSchedulerTarget())
                return ConditionalSchedulerInvoker.Invoke?.Invoke(predicate,
                    progress, completed);
        }

        private static bool IsNativeHelperSchedulerMethod(MethodBase method) =>
            method?.DeclaringType == typeof(LoadingGUI) && method.Name == "Hide" ||
            method?.DeclaringType == typeof(GameSave) &&
            method.Name == "LateSaveFixer";

        private static bool IsMatchingHelperScheduler(
            NativeStartupHelperToken token, MethodBase method) =>
            token != null &&
            (token.Kind == NativeStartupHelperKind.LoadingGuiHide &&
             method?.DeclaringType == typeof(LoadingGUI) && method.Name == "Hide" ||
             token.Kind == NativeStartupHelperKind.LateSaveFixer &&
             method?.DeclaringType == typeof(GameSave) &&
             method.Name == "LateSaveFixer");

        private static bool IsHelperTweenSchedulerMethod(MethodBase method,
            NativeStartupHelperKind kind) =>
            kind == NativeStartupHelperKind.BlackBackgroundHide &&
                method?.DeclaringType == typeof(LoadingGUI) &&
                method.Name == "ShowBlackBackground" ||
            kind == NativeStartupHelperKind.LoadingGuiHide &&
                IsLoadingGuiHideTimerCallback(method as MethodInfo);

        private static bool IsOwnedHelperTimerCallback(
            NativeStartupHelperKind kind, MethodInfo method) =>
            kind == NativeStartupHelperKind.LoadingGuiHide &&
                IsLoadingGuiHideTimerCallback(method) ||
            kind == NativeStartupHelperKind.LateSaveFixer &&
                IsLateSaveFixerTimerCallback(method);

        private static bool IsOwnedTimerAtSchedulerSite(MethodBase site,
            MethodInfo callback) =>
            site?.DeclaringType == typeof(LoadingGUI) && site.Name == "Hide" &&
                IsLoadingGuiHideTimerCallback(callback) ||
            site?.DeclaringType == typeof(GameSave) &&
                site.Name == "LateSaveFixer" &&
                IsLateSaveFixerTimerCallback(callback);

        private static bool IsOwnedTweenAtSchedulerSite(MethodBase site,
            MethodInfo completion) =>
            site?.DeclaringType == typeof(LoadingGUI) &&
                site.Name == "ShowBlackBackground" &&
                IsBlackBackgroundTweenCompletion(completion) ||
            site is MethodInfo method && IsLoadingGuiHideTimerCallback(method) &&
                IsLoadingGuiHideTweenCompletion(completion);

        private static bool IsOwnedHelperTweenCallback(
            NativeStartupHelperKind kind, MethodInfo method) =>
            kind == NativeStartupHelperKind.LoadingGuiHide &&
                IsLoadingGuiHideTweenCompletion(method) ||
            kind == NativeStartupHelperKind.BlackBackgroundHide &&
                IsBlackBackgroundTweenCompletion(method);

        private static bool TryGetCurrentOwner(out JoinerProfileManager owner,
            out object receipt) => NativeStartupRuntimeCoordinator.TryGetCurrent(
                out owner, out receipt, out _);

        private static bool RefuseShape(string shape, out string reason)
        {
            reason = "Native startup scheduler has an unsupported " + shape + ".";
            return false;
        }

        internal static bool TryWrapAtlasCallback(MethodInfo scheduler,
            Delegate callback, JoinerProfileManager owner, object receipt,
            out Delegate wrapped)
        {
            wrapped = callback;
            if (scheduler == null || scheduler.Name != "EnsureAllAtlasesLoaded" ||
                !scheduler.IsStatic || scheduler.ReturnType != typeof(void))
                return false;
            ParameterInfo[] parameters = scheduler.GetParameters();
            return parameters.Length == 1 && callback != null &&
                callback.GetType() == parameters[0].ParameterType &&
                IsNativeStartupCallback(callback.Method) &&
                IsVoidDelegate(parameters[0].ParameterType, Type.EmptyTypes) &&
                WrapVoid(callback, owner, receipt, once: true, out wrapped);
        }

        internal static bool TryWrapTimerCallback(MethodInfo scheduler,
            object[] arguments, JoinerProfileManager owner, object receipt,
            out bool completesTail)
        {
            completesTail = false;
            if (scheduler == null || scheduler.DeclaringType != typeof(GJTimer) ||
                scheduler.Name != "AddTimer" || !scheduler.IsStatic ||
                scheduler.ReturnType != typeof(GJTimer))
                return false;
            ParameterInfo[] parameters = scheduler.GetParameters();
            if (parameters.Length != 2 || parameters[0].ParameterType != typeof(float) ||
                parameters[1].ParameterType != typeof(GJTimer.VoidDelegate) ||
                arguments == null || arguments.Length != 2 ||
                !(arguments[1] is Delegate callback) || owner == null || receipt == null ||
                callback.GetType() != parameters[1].ParameterType ||
                !IsNativeStartupCallback(callback.Method))
                return false;
            completesTail = IsNativeStartupTailTimer((float)arguments[0], callback.Method);
            if (!WrapVoid(callback, owner, receipt, once: true,
                    out Delegate wrapped, completeTail: completesTail))
                return false;
            arguments[1] = wrapped;
            return true;
        }

        internal static bool IsNativeStartupHelperCallsite(MethodBase caller,
            MethodInfo helper, NativeStartupHelperKind kind)
        {
            if (caller == null || helper == null ||
                !IsNativeStartupContinuationMethod(caller)) return false;
            switch (kind)
            {
                case NativeStartupHelperKind.LoadingGuiHide:
                    return helper.DeclaringType == typeof(LoadingGUI) &&
                        helper.Name == "Hide" && CallsNativeMethod(caller as MethodInfo,
                            nameof(LoadingGUI.Hide), typeof(LoadingGUI));
                case NativeStartupHelperKind.LateSaveFixer:
                    return helper.DeclaringType == typeof(GameSave) &&
                        helper.Name == "LateSaveFixer" && CallsNativeMethod(caller as MethodInfo,
                            nameof(GameSave.LateSaveFixer), typeof(GameSave));
                default:
                    return false;
            }
        }

        internal static bool TryWrapOwnedHelperTimer(MethodInfo scheduler,
            float seconds, GJTimer.VoidDelegate callback,
            JoinerProfileManager owner, object receipt, MethodBase caller,
            out GJTimer.VoidDelegate wrapped, out NativeStartupHelperToken token,
            out bool allowCompleted, out bool requireCompleted)
        {
            wrapped = callback;
            token = null;
            allowCompleted = false;
            requireCompleted = false;
            if (scheduler == null || scheduler.DeclaringType != typeof(GJTimer) ||
                scheduler.Name != "AddTimer" || callback == null || owner == null ||
                receipt == null || Math.Abs(seconds - 0.1f) > 0.00001f)
                return false;

            NativeStartupHelperKind kind;
            object nativeRoot;
            object nativeOwnerRoot = null;
            bool helperCompleted;
            if (NativeStartupRuntimeCoordinator.TryGetCurrentHelperToken(
                    out NativeStartupHelperToken parentToken) &&
                ReferenceEquals(parentToken.Owner, owner) &&
                ReferenceEquals(parentToken.Receipt, receipt))
            {
                if (parentToken.Kind == NativeStartupHelperKind.LoadingGuiHide &&
                    IsLoadingGuiHideTimerCallback(callback.Method))
                {
                    kind = NativeStartupHelperKind.LoadingGuiHide;
                    nativeRoot = parentToken.NativeRoot;
                    helperCompleted = true;
                }
                else if (parentToken.Kind == NativeStartupHelperKind.LateSaveFixer &&
                         IsLateSaveFixerTimerCallback(callback.Method))
                {
                    kind = NativeStartupHelperKind.LateSaveFixer;
                    nativeRoot = parentToken.NativeRoot;
                    helperCompleted = true;
                }
                else return false;
            }
            else if (IsNativeStartupBlackBackgroundCallback(seconds,
                         callback.Method))
            {
                kind = NativeStartupHelperKind.BlackBackgroundHide;
                if (!NativeStartupHelperToken.TryCaptureBlackBackground(
                        out nativeOwnerRoot, out nativeRoot))
                    return false;
                helperCompleted = true;
            }
            else return false;

            token = new NativeStartupHelperToken(owner, receipt, callback.Method,
                kind, nativeRoot, nativeOwnerRoot);
            if (!token.IsCurrent(false) &&
                !(helperCompleted && token.IsCurrent(true))) return false;
            allowCompleted = helperCompleted;
            requireCompleted = kind == NativeStartupHelperKind.LateSaveFixer ||
                kind == NativeStartupHelperKind.BlackBackgroundHide;
            var gate = new NativeStartupRuntimeOnceGate();
            Action original = callback.Invoke;
            NativeStartupHelperToken capturedToken = token;
            bool capturedAllowCompleted = allowCompleted;
            bool capturedRequireCompleted = requireCompleted;
            wrapped = () => NativeStartupRuntimeCoordinator.InvokeOwnedHelper(
                owner, receipt, callback.Method, original, capturedToken, gate,
                capturedAllowCompleted, capturedRequireCompleted);
            return true;
        }

        internal static bool TryWrapHelperTweenCallback(
            MethodInfo changeAlpha, object[] arguments,
            NativeStartupHelperToken token)
        {
            if (changeAlpha == null || changeAlpha.DeclaringType !=
                    typeof(NGUIExtensionMethods) || changeAlpha.Name != "ChangeAlpha" ||
                arguments == null || arguments.Length != 7 || token == null ||
                !(arguments[4] is GJCommons.VoidDelegate callback))
                return false;
            bool expected = token.Kind == NativeStartupHelperKind.LoadingGuiHide
                ? IsLoadingGuiHideTweenCompletion(callback.Method)
                : token.Kind == NativeStartupHelperKind.BlackBackgroundHide &&
                  IsBlackBackgroundTweenCompletion(callback.Method);
            if (!expected) return false;
            var gate = new NativeStartupRuntimeOnceGate();
            Action original = callback.Invoke;
            arguments[4] = new GJCommons.VoidDelegate(() =>
                NativeStartupRuntimeCoordinator.InvokeOwnedHelper(token.Owner,
                    token.Receipt, callback.Method, original, token, gate,
                    token.Kind == NativeStartupHelperKind.LoadingGuiHide ||
                        token.Kind == NativeStartupHelperKind.BlackBackgroundHide,
                    token.Kind == NativeStartupHelperKind.BlackBackgroundHide));
            return true;
        }

        internal static bool IsNativeStartupBlackBackgroundCallback(float seconds,
            MethodInfo callback) =>
            Math.Abs(seconds - 0.1f) <= 0.00001f &&
            IsNativeStartupCallback(callback) &&
            CallsNativeMethod(callback, nameof(LoadingGUI.ShowBlackBackground),
                typeof(LoadingGUI));

        internal static IEnumerable<MethodInfo> EnumerateLoadingGuiHideTweenCallbacks() =>
            EnumerateMethods(typeof(LoadingGUI)).Where(IsLoadingGuiHideTweenCompletion);

        internal static IEnumerable<MethodInfo> EnumerateLoadingGuiHideTimerCallbacks() =>
            EnumerateMethods(typeof(LoadingGUI)).Where(IsLoadingGuiHideTimerCallback);

        private static IEnumerable<MethodInfo> EnumerateMethods(Type root)
        {
            var pending = new Stack<Type>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                Type type = pending.Pop();
                foreach (Type nested in type.GetNestedTypes(
                             BindingFlags.Public | BindingFlags.NonPublic))
                    pending.Push(nested);
                foreach (MethodInfo method in type.GetMethods(
                             BindingFlags.Instance | BindingFlags.Static |
                             BindingFlags.Public | BindingFlags.NonPublic |
                             BindingFlags.DeclaredOnly))
                    if (method.GetMethodBody() != null) yield return method;
            }
        }

        internal static bool IsLoadingGuiHideTimerCallback(MethodInfo method) =>
            IsNestedIn(method, typeof(LoadingGUI)) &&
            CallsNativeMethod(method, nameof(NGUIExtensionMethods.ChangeAlpha),
                typeof(NGUIExtensionMethods));

        private static bool IsLateSaveFixerTimerCallback(MethodInfo method) =>
            IsNestedIn(method, typeof(GameSave)) &&
            CallsNativeMethod(method, "RescanGDPoints", typeof(WorldMap));

        private static bool IsLoadingGuiHideTweenCompletion(MethodInfo method) =>
            IsNestedIn(method, typeof(LoadingGUI)) &&
            CallsNativeMethod(method, "TryInvoke") &&
            CallsNativeMethod(method, "SetActive", typeof(UnityEngine.GameObject));

        private static bool IsBlackBackgroundTweenCompletion(MethodInfo method) =>
            IsNestedIn(method, typeof(LoadingGUI)) &&
            CallsNativeMethod(method, "SetActive", typeof(UnityEngine.GameObject));

        private static bool IsNestedIn(MethodInfo method, Type declaringType)
        {
            if (method == null || method.GetMethodBody() == null) return false;
            for (Type type = method.DeclaringType; type != null;
                 type = type.DeclaringType)
                if (type == declaringType) return type != method.DeclaringType;
            return false;
        }

        internal static bool TryWrapConditionalCallbacks(MethodInfo scheduler,
            object[] arguments, JoinerProfileManager owner, object receipt)
        {
            if (!IsNativeConditionalChecker(scheduler) ||
                scheduler != NativeConditionalChecker)
                return false;
            ParameterInfo[] parameters = scheduler.GetParameters();
            if (parameters.Length != 3 || arguments == null || arguments.Length != 3 ||
                owner == null || receipt == null ||
                !(arguments[0] is Delegate predicate) ||
                !(arguments[1] is Delegate progress) ||
                !(arguments[2] is Delegate completed) ||
                predicate.GetType() != parameters[0].ParameterType ||
                progress.GetType() != parameters[1].ParameterType ||
                completed.GetType() != parameters[2].ParameterType ||
                !IsNativeStartupCallback(predicate.Method) ||
                !IsNativeStartupCallback(progress.Method) ||
                !IsNativeStartupCallback(completed.Method) ||
                !WrapPredicate(predicate, owner, receipt,
                    out Delegate wrappedPredicate) ||
                !WrapVoid(progress, owner, receipt, once: false,
                    out Delegate wrappedProgress) ||
                !WrapVoid(completed, owner, receipt, once: true,
                    out Delegate wrappedCompleted))
                return false;
            arguments[0] = wrappedPredicate;
            arguments[1] = wrappedProgress;
            arguments[2] = wrappedCompleted;
            return true;
        }

        internal static bool TryWrapIntroCallback(MethodInfo scheduler,
            object[] arguments, JoinerProfileManager owner, object receipt)
        {
            if (scheduler == null || scheduler.Name != "ShowIntro" ||
                !scheduler.IsStatic || scheduler.ReturnType != typeof(void))
                return false;
            ParameterInfo[] parameters = scheduler.GetParameters();
            if (parameters.Length != 3 ||
                parameters[1].ParameterType != typeof(bool) ||
                parameters[2].ParameterType != typeof(bool) ||
                !IsVoidDelegate(parameters[0].ParameterType, Type.EmptyTypes) ||
                arguments == null || arguments.Length != 3 ||
                !(arguments[0] is Action callback) ||
                callback.GetType() != parameters[0].ParameterType ||
                owner == null || receipt == null)
                return false;
            if (OwnedIntroCallbacks.TryGetValue(callback,
                    out IntroCallbackBinding existing))
                return ReferenceEquals(existing.Owner, owner) &&
                    ReferenceEquals(existing.Receipt, receipt);
            if (!IsNativeStartupCallback(callback.Method) ||
                !WrapIntro(callback, owner, receipt, out Delegate wrapped))
                return false;
            var owned = (Action)wrapped;
            OwnedIntroCallbacks.Add(owned, new IntroCallbackBinding(owner,
                receipt, callback.Method));
            arguments[0] = owned;
            return true;
        }

        internal static bool TryGetOwnedIntroCallback(Action callback,
            out JoinerProfileManager owner, out object receipt,
            out MethodInfo nativeCallback)
        {
            owner = null;
            receipt = null;
            nativeCallback = null;
            if (callback == null || !OwnedIntroCallbacks.TryGetValue(callback,
                    out IntroCallbackBinding binding))
                return false;
            owner = binding.Owner;
            receipt = binding.Receipt;
            nativeCallback = binding.NativeCallback;
            return owner != null && receipt != null && nativeCallback != null;
        }

        private static bool IsVoidDelegate(Type type, Type[] parameters)
        {
            MethodInfo invoke = type?.GetMethod("Invoke",
                BindingFlags.Instance | BindingFlags.Public);
            if (type == null || !typeof(Delegate).IsAssignableFrom(type) ||
                invoke == null || invoke.ReturnType != typeof(void)) return false;
            ParameterInfo[] actual = invoke.GetParameters();
            if (actual.Length != parameters.Length) return false;
            for (int i = 0; i < actual.Length; i++)
                if (actual[i].ParameterType != parameters[i]) return false;
            return true;
        }

        private static bool IsBooleanDelegate(Type type, Type[] parameters)
        {
            MethodInfo invoke = type?.GetMethod("Invoke",
                BindingFlags.Instance | BindingFlags.Public);
            if (type == null || !typeof(Delegate).IsAssignableFrom(type) ||
                invoke == null || invoke.ReturnType != typeof(bool)) return false;
            ParameterInfo[] actual = invoke.GetParameters();
            if (actual.Length != parameters.Length) return false;
            for (int i = 0; i < actual.Length; i++)
                if (actual[i].ParameterType != parameters[i]) return false;
            return true;
        }

        internal static bool IsNativeStartupCallback(MethodInfo method)
        {
            if (method == null || method.Name == "StartPlayingGame") return false;
            bool belongs = false;
            bool startupName = method.Name.IndexOf("StartPlayingGame",
                StringComparison.Ordinal) >= 0;
            for (Type declaring = method?.DeclaringType; declaring != null;
                 declaring = declaring.DeclaringType)
            {
                if (declaring.Name.IndexOf("StartPlayingGame",
                        StringComparison.Ordinal) >= 0)
                    startupName = true;
                if (declaring == typeof(SaveSlotsMenuGUI))
                {
                    belongs = true;
                    break;
                }
            }
            return belongs && startupName;
        }

        internal static bool IsNativeStartupContinuationMethod(MethodBase method) =>
            method != null &&
            ((method.DeclaringType == typeof(SaveSlotsMenuGUI) &&
              method.Name == "StartPlayingGame") ||
             IsNativeStartupCallback(method as MethodInfo));

        internal static bool IsNativeStartupTailTimer(float seconds,
            MethodInfo callback)
        {
            // The native .05-second closure is the one whose normal return
            // follows both LateSaveFixer and GlobalEventsCheck. Its nested
            // .1-second black-background child is a separate UI descendant
            // and must never complete startup readiness on its own.
            return Math.Abs(seconds - 0.05f) < 0.00001f &&
                IsNativeStartupCallback(callback) &&
                CallsNativeMethod(callback, "LateSaveFixer", typeof(GameSave)) &&
                CallsNativeMethod(callback, "GlobalEventsCheck", typeof(GameSave));
        }

        private static bool CallsNativeMethod(MethodInfo method, string name,
            Type declaringType = null)
        {
            return HasMethodCall(method, referenced => referenced?.Name == name &&
                (declaringType == null || referenced.DeclaringType == declaringType));
        }

        private static bool HasMethodCall(MethodInfo method,
            Func<MethodBase, bool> predicate)
        {
            try
            {
                byte[] il = method?.GetMethodBody()?.GetILAsByteArray();
                if (il == null) return false;
                int index = 0;
                while (index < il.Length)
                {
                    OpCode opCode;
                    byte first = il[index++];
                    if (first == 0xfe)
                    {
                        if (index >= il.Length) return false;
                        opCode = TwoByteOpCodes[il[index++]];
                    }
                    else opCode = OneByteOpCodes[first];
                    if (opCode.Size == 0) return false;
                    if (opCode.OperandType == OperandType.InlineMethod)
                    {
                        if (index + 4 > il.Length) return false;
                        int token = BitConverter.ToInt32(il, index);
                        MethodBase referenced = method.Module.ResolveMethod(token,
                            method.DeclaringType?.GetGenericArguments(),
                            method.IsGenericMethod ? method.GetGenericArguments() : null);
                        if (predicate(referenced)) return true;
                    }
                    int operandSize = OperandSize(opCode.OperandType, il, index);
                    if (operandSize == int.MaxValue || index + operandSize > il.Length)
                        return false;
                    index += operandSize;
                }
            }
            catch (Exception) { return false; }
            return false;
        }

        private static int OperandSize(OperandType operandType, byte[] il, int index)
        {
            switch (operandType)
            {
                case OperandType.InlineNone: return 0;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar: return 1;
                case OperandType.InlineVar: return 2;
                case OperandType.InlineI:
                case OperandType.InlineBrTarget:
                case OperandType.InlineField:
                case OperandType.InlineMethod:
                case OperandType.InlineSig:
                case OperandType.InlineString:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                case OperandType.ShortInlineR: return 4;
                case OperandType.InlineI8:
                case OperandType.InlineR: return 8;
                case OperandType.InlineSwitch:
                    if (index + 4 > il.Length) return int.MaxValue;
                    int count = BitConverter.ToInt32(il, index);
                    return count < 0 || count > (il.Length - index - 4) / 4
                        ? int.MaxValue : 4 + count * 4;
                default: return int.MaxValue;
            }
        }

        private static bool WrapVoid(Delegate callback,
            JoinerProfileManager owner, object receipt, bool once,
            out Delegate wrapped, bool completeTail = false)
        {
            wrapped = callback;
            if (callback == null || owner == null || receipt == null ||
                !IsVoidDelegate(callback.GetType(), Type.EmptyTypes) ||
                callback.GetInvocationList().Length != 1 || InvokeOwnedMethod == null)
                return false;

            Expression callbackInvocation = Expression.Invoke(
                Expression.Constant(callback, callback.GetType()));
            Action invokeOriginal = Expression.Lambda<Action>(callbackInvocation).Compile();
            var onceGate = once ? new NativeStartupRuntimeOnceGate() : null;
            Expression invoke = Expression.Call(InvokeOwnedMethod,
                Expression.Constant(owner), Expression.Constant(receipt),
                Expression.Constant(callback.Method, typeof(MethodBase)),
                Expression.Constant(invokeOriginal), Expression.Constant(once),
                Expression.Constant(onceGate, typeof(object)),
                Expression.Constant(completeTail));
            Expression body = Expression.Block(invoke, Expression.Empty());
            wrapped = Expression.Lambda(callback.GetType(), body).Compile();
            return true;
        }

        private static bool WrapPredicate(Delegate callback,
            JoinerProfileManager owner, object receipt, out Delegate wrapped)
        {
            wrapped = callback;
            if (callback == null || owner == null || receipt == null ||
                !IsBooleanDelegate(callback.GetType(), Type.EmptyTypes) ||
                callback.GetInvocationList().Length != 1 ||
                InvokePredicateMethod == null)
                return false;
            var original = Expression.Lambda<Func<bool>>(
                Expression.Invoke(Expression.Constant(callback, callback.GetType())))
                .Compile();
            var result = Expression.Variable(typeof(bool), "result");
            var current = Expression.Variable(typeof(bool), "current");
            Expression invoke = Expression.Call(InvokePredicateMethod,
                Expression.Constant(owner), Expression.Constant(receipt),
                Expression.Constant(callback.Method, typeof(MethodBase)),
                Expression.Constant(original), result);
            Expression body = Expression.Block(new[] { result, current },
                Expression.Assign(current, invoke),
                Expression.Condition(current, result, Expression.Constant(true)));
            wrapped = Expression.Lambda(callback.GetType(), body).Compile();
            return true;
        }

        private static bool WrapIntro(Delegate callback,
            JoinerProfileManager owner, object receipt, out Delegate wrapped)
        {
            wrapped = callback;
            if (callback == null || owner == null || receipt == null ||
                !IsVoidDelegate(callback.GetType(), Type.EmptyTypes) ||
                callback.GetInvocationList().Length != 1)
                return false;
            if (callback.GetType() != typeof(Action)) return false;
            Action original = (Action)callback;
            var onceGate = new NativeStartupRuntimeOnceGate();
            Action complete = () =>
            {
                if (!owner.IsCurrentNativeStartupReceipt(receipt) ||
                    Interlocked.Exchange(ref onceGate.Value, 1) != 0 ||
                    !NativeStartupRuntimeCoordinator.TryEnterCallback(owner,
                        receipt, callback.Method, out IDisposable scope))
                    return;
                using (scope)
                {
                    if (!owner.IsCurrentNativeStartupReceipt(receipt)) return;
                    try
                    {
                        original();
                        if (!owner.ApplyCurrentNativeStartupPosition(receipt))
                            owner.RetireNativeStartupReceipt(receipt);
                    }
                    catch
                    {
                        owner.RetireNativeStartupReceipt(receipt);
                        throw;
                    }
                }
            };
            wrapped = new Action(complete);
            return true;
        }

        private static void InvokeVoid(JoinerProfileManager owner,
            object receipt, MethodBase method, Action callback, bool once,
            object onceGate, bool completeTail)
        {
            NativeStartupRuntimeCoordinator.InvokeOwned(owner, receipt,
                method, callback, once, onceGate, completeTail);
        }

        private static bool InvokePredicate(JoinerProfileManager owner,
            object receipt, MethodBase method, Func<bool> callback,
            out bool result)
        {
            bool current = NativeStartupRuntimeCoordinator.InvokeOwnedPredicate(
                owner, receipt, method, callback, out result);
            return current;
        }
    }
}
