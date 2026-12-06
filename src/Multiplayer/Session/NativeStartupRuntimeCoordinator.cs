using System;
using System.Reflection;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum NativeStartupHelperKind
    {
        LoadingGuiHide,
        LateSaveFixer,
        BlackBackgroundHide
    }

    /// <summary>
    /// A closed token created only by the matching native helper patch. It
    /// carries the exact UI/save root across that helper's deferred children.
    /// </summary>
    internal sealed class NativeStartupHelperToken
    {
        private static readonly FieldInfo LoadingGuiInstanceField =
            typeof(LoadingGUI).GetField("_me", BindingFlags.Static |
                BindingFlags.Public | BindingFlags.NonPublic);
        private static readonly FieldInfo GuiElementsInstanceField =
            typeof(GUIElements).GetField("_instance", BindingFlags.Static |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        private static readonly FieldInfo BlackBackgroundField =
            typeof(GUIElements).GetField("black_background",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.DeclaredOnly);

        internal readonly JoinerProfileManager Owner;
        internal readonly object Receipt;
        internal readonly MethodInfo HelperMethod;
        internal readonly NativeStartupHelperKind Kind;
        internal readonly object NativeRoot;
        internal readonly object NativeOwnerRoot;

        internal NativeStartupHelperToken(JoinerProfileManager owner,
            object receipt, MethodInfo helperMethod,
            NativeStartupHelperKind kind, object nativeRoot,
            object nativeOwnerRoot = null)
        {
            Owner = owner;
            Receipt = receipt;
            HelperMethod = helperMethod;
            Kind = kind;
            NativeRoot = nativeRoot;
            NativeOwnerRoot = nativeOwnerRoot;
        }

        internal static bool TryCaptureBlackBackground(out object guiRoot,
            out object background)
        {
            guiRoot = null;
            background = null;
            if (GuiElementsInstanceField == null ||
                GuiElementsInstanceField.DeclaringType != typeof(GUIElements) ||
                !GuiElementsInstanceField.IsStatic ||
                !GuiElementsInstanceField.IsPrivate ||
                GuiElementsInstanceField.FieldType != typeof(GUIElements) ||
                BlackBackgroundField == null ||
                BlackBackgroundField.DeclaringType != typeof(GUIElements) ||
                BlackBackgroundField.IsStatic)
                return false;

            try
            {
                object currentGui = GuiElementsInstanceField.GetValue(null);
                object currentBackground = currentGui == null ? null :
                    BlackBackgroundField.GetValue(currentGui);
                if (currentGui == null || currentBackground == null) return false;
                guiRoot = currentGui;
                background = currentBackground;
                return true;
            }
            catch (Exception)
            {
                guiRoot = null;
                background = null;
                return false;
            }
        }

        internal bool IsCurrent(bool allowCompleted)
        {
            bool receiptCurrent = Owner != null && Receipt != null &&
                (Owner.IsCurrentNativeStartupReceipt(Receipt) ||
                 (allowCompleted && Owner.IsCompletedNativeStartupReceipt(Receipt)));
            if (!receiptCurrent) return false;
            try
            {
                switch (Kind)
                {
                    case NativeStartupHelperKind.LoadingGuiHide:
                        return ReferenceEquals(LoadingGuiInstanceField?.GetValue(null),
                            NativeRoot);
                    case NativeStartupHelperKind.BlackBackgroundHide:
                        return NativeRoot != null && NativeOwnerRoot != null &&
                            TryCaptureBlackBackground(out object guiRoot,
                                out object background) &&
                            ReferenceEquals(guiRoot, NativeOwnerRoot) &&
                            ReferenceEquals(background, NativeRoot);
                    case NativeStartupHelperKind.LateSaveFixer:
                        return NativeRoot is GameSave save &&
                            Owner.IsNativeStartupReceiptSave(Receipt, save);
                    default:
                        return false;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Carries only manager-produced private receipts across the original
    /// StartPlayingGame stack and its exact scheduled descendants. There is no
    /// API for adopting authority from MainGame.me or another current global.
    /// </summary>
    internal static class NativeStartupRuntimeCoordinator
    {
        private sealed class Frame
        {
            internal readonly JoinerProfileManager Owner;
            internal readonly object Receipt;
            internal readonly MethodBase CallbackMethod;
            internal readonly Frame Parent;
            internal readonly bool IsStartCall;
            internal readonly NativeStartupHelperToken HelperToken;
            internal readonly bool AllowCompleted;

            internal Frame(JoinerProfileManager owner, object receipt,
                MethodBase callbackMethod, Frame parent, bool isStartCall,
                NativeStartupHelperToken helperToken = null,
                bool allowCompleted = false)
            {
                Owner = owner;
                Receipt = receipt;
                CallbackMethod = callbackMethod;
                Parent = parent;
                IsStartCall = isStartCall;
                HelperToken = helperToken;
                AllowCompleted = allowCompleted;
            }
        }

        private sealed class FrameToken : IDisposable
        {
            private readonly Frame frame;
            private int disposed;

            internal FrameToken(Frame frame) => this.frame = frame;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0) return;
                if (ReferenceEquals(current, frame))
                {
                    current = frame.Parent;
                    return;
                }

                // An out-of-order scope can retire only its own exact receipt.
                frame.Owner?.RetireNativeStartupReceipt(frame.Receipt);
            }
        }

        [ThreadStatic]
        private static Frame current;
        [ThreadStatic]
        private static int nativeSchedulerCallDepth;

        private sealed class NativeSchedulerCallToken : IDisposable
        {
            private int disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) == 0 &&
                    nativeSchedulerCallDepth > 0)
                    nativeSchedulerCallDepth--;
            }
        }

        internal static IDisposable EnterNativeSchedulerCall()
        {
            nativeSchedulerCallDepth++;
            return new NativeSchedulerCallToken();
        }

        internal static bool IsInvokingNativeScheduler =>
            nativeSchedulerCallDepth > 0;

        internal static IDisposable EnterStartCall(JoinerProfileManager owner,
            object exactReceipt, MethodBase exactStartMethod)
        {
            if (owner == null || exactReceipt == null || exactStartMethod == null ||
                !owner.IsCurrentNativeStartupReceipt(exactReceipt))
                return null;
            Frame frame = new Frame(owner, exactReceipt, exactStartMethod,
                current, true);
            current = frame;
            return new FrameToken(frame);
        }

        internal static bool TryGetCurrent(out JoinerProfileManager owner,
            out object receipt, out MethodBase scopeMethod)
        {
            Frame frame = current;
            owner = frame?.Owner;
            receipt = frame?.Receipt;
            scopeMethod = frame?.CallbackMethod;
            if (frame == null) return false;
            if (!IsFrameCurrent(frame))
            {
                owner?.RetireNativeStartupReceipt(receipt);
                owner = null;
                receipt = null;
                scopeMethod = null;
                return false;
            }
            return true;
        }

        internal static bool HasActiveFrame => current != null;

        /// <summary>
        /// No receipt is the ordinary offline path. A stale receipt is retired
        /// locally so the transpiled native continuation can stop its remainder.
        /// Exceptions from real native calls are never converted to staleness.
        /// </summary>
        internal static bool IsCurrentNativeStartupContinuation()
        {
            Frame frame = current;
            if (frame == null) return true;
            bool valid = IsFrameCurrent(frame);
            if (!valid)
                frame.Owner?.RetireNativeStartupReceipt(frame.Receipt);
            return valid;
        }

        internal static bool TryEnterCallback(JoinerProfileManager owner,
            object receipt, MethodBase callbackMethod, out IDisposable scope)
        {
            scope = null;
            if (owner == null || receipt == null || callbackMethod == null ||
                !owner.IsCurrentNativeStartupReceipt(receipt))
                return false;
            current = new Frame(owner, receipt, callbackMethod, current, false);
            scope = new FrameToken(current);
            return true;
        }

        internal static IDisposable EnterHelper(JoinerProfileManager owner,
            object receipt, MethodInfo helperMethod,
            NativeStartupHelperToken helperToken, bool allowCompleted = false)
        {
            if (owner == null || receipt == null || helperMethod == null ||
                helperToken == null || !helperToken.IsCurrent(allowCompleted))
                return null;
            var frame = new Frame(owner, receipt, helperMethod, current, false,
                helperToken, allowCompleted);
            current = frame;
            return new FrameToken(frame);
        }

        internal static bool TryGetCurrentHelperToken(
            out NativeStartupHelperToken helperToken)
        {
            helperToken = null;
            Frame frame = current;
            if (frame == null || frame.HelperToken == null ||
                !TryGetCurrent(out _, out _, out _))
                return false;
            helperToken = frame.HelperToken;
            return helperToken.IsCurrent(frame.AllowCompleted);
        }

        /// <summary>
        /// Reads the captured helper identity without turning ambient current
        /// state into authority. Callsite adapters use this to distinguish an
        /// explicitly owned stale descendant from ordinary work nested under
        /// an unrelated or retired startup frame.
        /// </summary>
        internal static bool TryGetCapturedHelperToken(
            out NativeStartupHelperToken helperToken, out bool allowCompleted)
        {
            Frame frame = current;
            helperToken = frame?.HelperToken;
            allowCompleted = frame?.AllowCompleted == true;
            return helperToken != null;
        }

        internal static bool InvokeOwnedHelper(JoinerProfileManager owner,
            object receipt, MethodBase callbackMethod, Action callback,
            NativeStartupHelperToken helperToken,
            NativeStartupRuntimeOnceGate onceGate, bool allowCompleted,
            bool requireCompleted)
        {
            if (owner == null || receipt == null || callbackMethod == null ||
                callback == null || helperToken == null || onceGate == null ||
                !helperToken.IsCurrent(allowCompleted))
                return false;
            bool currentReceipt = owner.IsCurrentNativeStartupReceipt(receipt);
            bool completedReceipt = allowCompleted &&
                owner.IsCompletedNativeStartupReceipt(receipt);
            if (requireCompleted && !completedReceipt) return false;
            if (!currentReceipt && !completedReceipt) return false;
            if (Interlocked.Exchange(ref onceGate.Value, 1) != 0) return false;

            Frame frame = new Frame(owner, receipt, callbackMethod, current,
                false, helperToken, allowCompleted);
            current = frame;
            using (new FrameToken(frame))
            {
                if (!IsFrameCurrent(frame) || !helperToken.IsCurrent(allowCompleted))
                    return false;
                try
                {
                    callback();
                }
                catch
                {
                    owner.RetireNativeStartupReceipt(receipt);
                    throw;
                }
                return IsFrameCurrent(frame) &&
                    helperToken.IsCurrent(allowCompleted);
            }
        }

        private static bool IsFrameCurrent(Frame frame)
        {
            if (frame == null || frame.Owner == null || frame.Receipt == null)
                return false;
            if (frame.Owner.IsCurrentNativeStartupReceipt(frame.Receipt))
                return frame.HelperToken == null ||
                    frame.HelperToken.IsCurrent(false);
            return frame.AllowCompleted && frame.HelperToken != null &&
                frame.Owner.IsCompletedNativeStartupReceipt(frame.Receipt) &&
                frame.HelperToken.IsCurrent(true);
        }

        internal static bool InvokeOwned(JoinerProfileManager owner,
            object receipt, MethodBase callbackMethod, Action callback,
            bool once, object onceGate, bool completeTail)
        {
            if (owner == null || receipt == null || callbackMethod == null ||
                callback == null)
                return false;
            if (!owner.IsCurrentNativeStartupReceipt(receipt))
            {
                owner.RetireNativeStartupReceipt(receipt);
                return false;
            }
            if (once && onceGate != null &&
                Interlocked.Exchange(ref ((NativeStartupRuntimeOnceGate)onceGate).Value, 1) != 0)
                return false;

            if (!TryEnterCallback(owner, receipt, callbackMethod,
                    out IDisposable scope))
                return false;
            using (scope)
            {
                if (!owner.IsCurrentNativeStartupReceipt(receipt))
                {
                    owner.RetireNativeStartupReceipt(receipt);
                    return false;
                }
                try
                {
                    callback();
                }
                catch
                {
                    // A native exception is not an ownership miss. Retire only
                    // the exact startup receipt, then preserve the original
                    // exception and stack for the game's normal error path.
                    owner.RetireNativeStartupReceipt(receipt);
                    throw;
                }
                if (completeTail)
                    return owner.CompleteNativeStartupTail(receipt);
                bool stillCurrent = owner.IsCurrentNativeStartupReceipt(receipt);
                if (!stillCurrent) owner.RetireNativeStartupReceipt(receipt);
                return stillCurrent;
            }
        }

        internal static bool InvokeOwnedPredicate(JoinerProfileManager owner,
            object receipt, MethodBase callbackMethod, Func<bool> predicate,
            out bool result)
        {
            result = true;
            if (owner == null || receipt == null || callbackMethod == null ||
                predicate == null)
                return false;
            if (!owner.IsCurrentNativeStartupReceipt(receipt))
            {
                owner.RetireNativeStartupReceipt(receipt);
                return false;
            }
            if (!TryEnterCallback(owner, receipt, callbackMethod,
                    out IDisposable scope))
                return false;
            using (scope)
            {
                if (!owner.IsCurrentNativeStartupReceipt(receipt))
                {
                    owner.RetireNativeStartupReceipt(receipt);
                    return false;
                }
                try
                {
                    result = predicate();
                }
                catch
                {
                    owner.RetireNativeStartupReceipt(receipt);
                    throw;
                }
                bool stillCurrent = owner.IsCurrentNativeStartupReceipt(receipt);
                if (!stillCurrent) owner.RetireNativeStartupReceipt(receipt);
                return stillCurrent;
            }
        }
    }

    internal sealed class NativeStartupRuntimeOnceGate
    {
        internal int Value;
    }
}
