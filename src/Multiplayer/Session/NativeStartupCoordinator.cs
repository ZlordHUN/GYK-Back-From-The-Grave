using System;
using System.Reflection;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Non-authoritative test-model roots. The model permits caller-supplied
    /// predicates so boundary scenarios can vary their liveness; production
    /// code must use JoinerProfileManager's sealed native-root owner instead.
    /// </summary>
    internal sealed class NativeStartupModelAdmissionEvidence
    {
        internal NativeStartupModelAdmissionEvidence(object startCall, object game,
            object save, object slot, object worldRoot, object worldGeneration,
            object actorBinding, ulong actorSteamId, object preparation,
            object preparedAttempt, object selectedCheckpoint, object selectedHead,
            Func<bool> isCurrent)
        {
            StartCall = startCall;
            Game = game;
            Save = save;
            Slot = slot;
            WorldRoot = worldRoot;
            WorldGeneration = worldGeneration;
            ActorBinding = actorBinding;
            ActorSteamId = actorSteamId;
            Preparation = preparation;
            PreparedAttempt = preparedAttempt;
            SelectedCheckpoint = selectedCheckpoint;
            SelectedHead = selectedHead;
            IsCurrent = isCurrent;
        }

        internal object StartCall { get; }
        internal object Game { get; }
        internal object Save { get; }
        internal object Slot { get; }
        internal object WorldRoot { get; }
        internal object WorldGeneration { get; }
        internal object ActorBinding { get; }
        internal ulong ActorSteamId { get; }
        internal object Preparation { get; }
        internal object PreparedAttempt { get; }
        internal object SelectedCheckpoint { get; }
        internal object SelectedHead { get; }
        internal Func<bool> IsCurrent { get; }
    }

    /// <summary>
    /// Harness-only call model. It is not a product startup admission.
    /// </summary>
    internal sealed class NativeStartupModelAdmission
    {
        private readonly int threadId;
        private readonly Func<bool> isCurrent;
        private NativeStartupReceiptModel receipt;
        private NativeStartupModelInstallEvidence installEvidence;
        private int retired;

        internal NativeStartupModelAdmission(NativeStartupModelAdmissionEvidence evidence)
        {
            Evidence = evidence ?? throw new ArgumentNullException(nameof(evidence));
            if (evidence.StartCall == null || evidence.Game == null ||
                evidence.Save == null || evidence.Slot == null ||
                evidence.WorldRoot == null || evidence.WorldGeneration == null ||
                evidence.ActorBinding == null || evidence.ActorSteamId == 0UL ||
                evidence.Preparation == null || evidence.PreparedAttempt == null ||
                evidence.SelectedCheckpoint == null || evidence.SelectedHead == null ||
                evidence.IsCurrent == null)
                throw new ArgumentException("native startup admission roots are incomplete", nameof(evidence));
            threadId = Thread.CurrentThread.ManagedThreadId;
            isCurrent = evidence.IsCurrent;
        }

        internal NativeStartupModelAdmissionEvidence Evidence { get; }
        internal object StartCall => Evidence.StartCall;
        internal NativeStartupReceiptModel Receipt => Volatile.Read(ref receipt);

        internal bool IsCurrent
        {
            get
            {
                if (Volatile.Read(ref retired) != 0 ||
                    Thread.CurrentThread.ManagedThreadId != threadId)
                    return false;
                NativeStartupReceiptModel activeReceipt = Volatile.Read(ref receipt);
                if (activeReceipt?.Phase == NativeStartupPhase.SpawnPromoted)
                    return activeReceipt.IsCurrent;
                return isCurrent();
            }
        }

        internal bool TrySealSuccessfulInstall(NativeStartupModelInstallEvidence candidate,
            out NativeStartupReceiptModel sealedReceipt)
        {
            sealedReceipt = null;
            if (!MatchesAdmission(candidate) || !IsCurrent ||
                candidate.IsPreparedCurrent == null ||
                candidate.IsPromotedWorldCurrent == null)
                return false;
            bool prepared = candidate.IsPreparedCurrent();
            if (!prepared || !IsCurrent) return false;

            NativeStartupReceiptModel existing = Volatile.Read(ref receipt);
            if (existing != null)
            {
                if (!existing.IsSameInstall(candidate) || !existing.IsCurrent)
                    return false;
                sealedReceipt = existing;
                return true;
            }

            var created = new NativeStartupReceiptModel(candidate);
            existing = Interlocked.CompareExchange(ref receipt, created, null);
            if (existing != null)
            {
                created.Retire();
                if (!existing.IsSameInstall(candidate) || !existing.IsCurrent)
                    return false;
                sealedReceipt = existing;
                return true;
            }
            if (!IsCurrent || !created.IsCurrent)
            {
                created.Retire();
                return false;
            }
            installEvidence = candidate;
            NativeStartupModelReceiptRegistry.Register(created, this);
            sealedReceipt = created;
            return true;
        }

        internal bool IsSameAdmission(NativeStartupModelAdmissionEvidence candidate) =>
            candidate != null &&
            ReferenceEquals(Evidence.StartCall, candidate.StartCall) &&
            ReferenceEquals(Evidence.Game, candidate.Game) &&
            ReferenceEquals(Evidence.Save, candidate.Save) &&
            ReferenceEquals(Evidence.Slot, candidate.Slot) &&
            ReferenceEquals(Evidence.WorldRoot, candidate.WorldRoot) &&
            ReferenceEquals(Evidence.WorldGeneration, candidate.WorldGeneration) &&
            ReferenceEquals(Evidence.ActorBinding, candidate.ActorBinding) &&
            Evidence.ActorSteamId == candidate.ActorSteamId &&
            ReferenceEquals(Evidence.Preparation, candidate.Preparation) &&
            ReferenceEquals(Evidence.PreparedAttempt, candidate.PreparedAttempt) &&
            ReferenceEquals(Evidence.SelectedCheckpoint, candidate.SelectedCheckpoint) &&
            ReferenceEquals(Evidence.SelectedHead, candidate.SelectedHead);

        internal bool IsSameInstallEvidence(NativeStartupModelInstallEvidence candidate) =>
            installEvidence != null &&
            ReferenceEquals(installEvidence.StartCall, candidate?.StartCall) &&
            ReferenceEquals(installEvidence.InstalledItem, candidate?.InstalledItem) &&
            ReferenceEquals(installEvidence.Preparation, candidate?.Preparation) &&
            ReferenceEquals(installEvidence.PreparedAttempt, candidate?.PreparedAttempt);

        internal void Retire()
        {
            Interlocked.Exchange(ref retired, 1);
            NativeStartupReceiptModel activeReceipt = Volatile.Read(ref receipt);
            activeReceipt?.Retire();
            NativeStartupModelReceiptRegistry.Retire(activeReceipt);
        }

        private bool MatchesAdmission(NativeStartupModelInstallEvidence candidate)
        {
            return candidate != null &&
                ReferenceEquals(Evidence.StartCall, candidate.StartCall) &&
                ReferenceEquals(Evidence.Game, candidate.Game) &&
                ReferenceEquals(Evidence.Save, candidate.Save) &&
                ReferenceEquals(Evidence.Slot, candidate.Slot) &&
                ReferenceEquals(Evidence.WorldRoot, candidate.WorldRoot) &&
                ReferenceEquals(Evidence.WorldGeneration, candidate.WorldGeneration) &&
                ReferenceEquals(Evidence.ActorBinding, candidate.ActorBinding) &&
                Evidence.ActorSteamId == candidate.ActorSteamId &&
                ReferenceEquals(Evidence.Preparation, candidate.Preparation) &&
                ReferenceEquals(Evidence.PreparedAttempt, candidate.PreparedAttempt) &&
                ReferenceEquals(Evidence.SelectedCheckpoint, candidate.SelectedCheckpoint) &&
                ReferenceEquals(Evidence.SelectedHead, candidate.SelectedHead) &&
                candidate.InstalledItem != null;
        }
    }

    /// <summary>
    /// Thread-local call and callback scopes for the Unity main thread. Every
    /// asynchronous wrapper closes over one sealed receipt; no wrapper asks
    /// the current manager or global save to identify its successor.
    /// </summary>
    internal static class NativeStartupCoordinatorModel
    {
        private sealed class Frame
        {
            internal readonly NativeStartupModelAdmission Admission;
            internal NativeStartupReceiptModel Receipt;
            internal readonly MethodBase CallbackMethod;
            internal readonly Frame Parent;
            internal readonly bool IsStartCall;

            internal Frame(NativeStartupModelAdmission admission,
                NativeStartupReceiptModel receipt, MethodBase callbackMethod,
                Frame parent, bool isStartCall)
            {
                Admission = admission;
                Receipt = receipt;
                CallbackMethod = callbackMethod;
                Parent = parent;
                IsStartCall = isStartCall;
            }
        }

        private sealed class FrameToken : IDisposable
        {
            private readonly Frame frame;
            private int disposed;

            internal FrameToken(Frame ownedFrame) => frame = ownedFrame;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0) return;
                if (ReferenceEquals(current, frame))
                {
                    current = frame.Parent;
                    return;
                }

                // An out-of-order owner can retire only its own claim. It must
                // never pop or invalidate a newer reentrant startup frame.
                frame.Admission?.Retire();
            }
        }

        [ThreadStatic]
        private static Frame current;

        internal static IDisposable EnterStartCall(NativeStartupModelAdmission admission)
        {
            if (admission == null || !admission.IsCurrent) return null;
            var frame = new Frame(admission, null, null, current, true);
            current = frame;
            return new FrameToken(frame);
        }

        internal static NativeStartupModelAdmission CurrentAdmission =>
            current?.IsStartCall == true && current.Admission?.IsCurrent == true
                ? current.Admission : null;

        internal static NativeStartupReceiptModel CurrentReceipt =>
            current?.Receipt?.IsCurrent == true ? current.Receipt : null;

        internal static bool TryCaptureSuccessfulInstall(
            NativeStartupModelInstallEvidence evidence,
            out NativeStartupReceiptModel receipt)
        {
            receipt = null;
            Frame frame = current;
            if (frame?.IsStartCall != true || frame.Admission == null ||
                !frame.Admission.IsCurrent ||
                !frame.Admission.TrySealSuccessfulInstall(evidence, out receipt))
            {
                receipt = null;
                return false;
            }
            frame.Receipt = receipt;
            return true;
        }

        internal static IDisposable EnterNativeCallback(
            NativeStartupReceiptModel receipt, MethodBase callbackMethod)
        {
            if (receipt == null || callbackMethod == null || !receipt.IsCurrent)
                return null;
            NativeStartupModelAdmission owner = FindAdmission(receipt);
            if (owner == null || !owner.IsCurrent) return null;
            var frame = new Frame(owner, receipt, callbackMethod, current, false);
            current = frame;
            return new FrameToken(frame);
        }

        internal static NativeStartupReceiptModel CurrentReceiptForScheduler(
            MethodBase callerMethod)
        {
            Frame frame = current;
            if (callerMethod == null || frame?.Receipt?.IsCurrent != true ||
                !Equals(frame.CallbackMethod, callerMethod))
                return null;
            return frame.Receipt;
        }

        /// <summary>
        /// Called by the native-method transpiler after each operation that
        /// could reenter load/session state. No ambient startup means ordinary
        /// game code proceeds untouched.
        /// </summary>
        internal static bool IsCurrentNativeStartupContinuation()
        {
            Frame frame = current;
            if (frame == null) return true;
            if (frame.Receipt != null) return frame.Receipt.IsCurrent;
            return frame.IsStartCall && frame.Admission?.IsCurrent == true;
        }

        internal static void RetireCurrentStartCall()
        {
            Frame frame = current;
            if (frame?.IsStartCall == true)
                frame.Admission?.Retire();
        }

        internal static bool TryPromoteCurrentSpawn(object player,
            object playerItem, Func<bool> exactNativePromotionCurrent)
        {
            NativeStartupReceiptModel receipt = CurrentReceipt;
            return receipt != null && receipt.TryPromoteSpawn(player,
                playerItem, exactNativePromotionCurrent);
        }

        internal static bool CompleteCurrentTail()
        {
            NativeStartupReceiptModel receipt = CurrentReceipt;
            if (receipt == null || !receipt.CompleteTail()) return false;
            NativeStartupModelReceiptRegistry.Retire(receipt);
            return true;
        }

        internal static void InvokeOwned(NativeStartupReceiptModel receipt,
            MethodBase callbackMethod, Action callback, bool once,
            object onceGate)
        {
            if (receipt == null || callback == null || callbackMethod == null ||
                !receipt.IsCurrent)
                return;
            if (once && onceGate != null &&
                Interlocked.Exchange(ref ((NativeStartupModelOnceGate)onceGate).Value, 1) != 0)
                return;
            using (EnterNativeCallback(receipt, callbackMethod))
            {
                if (ReferenceEquals(CurrentReceipt, receipt) && receipt.IsCurrent)
                    callback();
            }
        }

        internal static bool InvokeOwnedPredicate(NativeStartupReceiptModel receipt,
            MethodBase callbackMethod, Func<bool> predicate)
        {
            if (receipt == null || callbackMethod == null || predicate == null ||
                !receipt.IsCurrent)
                return true;
            using (EnterNativeCallback(receipt, callbackMethod))
            {
                if (!ReferenceEquals(CurrentReceipt, receipt) || !receipt.IsCurrent)
                    return true;
                return predicate();
            }
        }

        private static NativeStartupModelAdmission FindAdmission(
            NativeStartupReceiptModel receipt)
        {
            for (Frame frame = current; frame != null; frame = frame.Parent)
                if (ReferenceEquals(frame.Receipt, receipt)) return frame.Admission;
            return NativeStartupModelReceiptRegistry.Find(receipt);
        }

    }

    internal sealed class NativeStartupModelOnceGate
    {
        internal int Value;
    }

    /// <summary>
    /// Harness lookup for receipt models after their start frame has returned.
    /// </summary>
    internal static class NativeStartupModelReceiptRegistry
    {
        private static readonly object Sync = new object();
        private static readonly System.Collections.Generic.Dictionary<NativeStartupReceiptModel,
            NativeStartupModelAdmission> Owners =
            new System.Collections.Generic.Dictionary<NativeStartupReceiptModel,
                NativeStartupModelAdmission>(ReferenceComparer<NativeStartupReceiptModel>.Instance);

        internal static void Register(NativeStartupReceiptModel receipt,
            NativeStartupModelAdmission admission)
        {
            if (receipt == null || admission == null) return;
            lock (Sync) Owners[receipt] = admission;
        }

        internal static NativeStartupModelAdmission Find(NativeStartupReceiptModel receipt)
        {
            if (receipt == null) return null;
            lock (Sync)
                return Owners.TryGetValue(receipt, out NativeStartupModelAdmission owner)
                    ? owner : null;
        }

        internal static void Retire(NativeStartupReceiptModel receipt)
        {
            if (receipt == null) return;
            lock (Sync) Owners.Remove(receipt);
        }

        private sealed class ReferenceComparer<T> :
            System.Collections.Generic.IEqualityComparer<T> where T : class
        {
            internal static readonly ReferenceComparer<T> Instance = new ReferenceComparer<T>();
            public bool Equals(T left, T right) => ReferenceEquals(left, right);
            public int GetHashCode(T value) =>
                System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }
    }
}
