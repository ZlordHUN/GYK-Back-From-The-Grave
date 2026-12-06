using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal enum ObservedNativeMovementCommandKind
    {
        GoTo,
        FollowTarget,
        StopMovement,
        SetSpeed
    }

    // A receipt represents the admitted observer lease, not the native route's
    // transient state/callback fields. Native completion is allowed to clear
    // those fields without ending the lease's ownership interval.
    internal sealed class ObservedNativeMovementLeaseReceipt
    {
        internal readonly MovementComponent Movement;
        internal readonly object LeaseToken;
        internal readonly object PresentationToken;
        internal readonly Func<bool> OwnerCurrent;
        internal readonly Func<bool> OwnerDetached;

        private readonly ObservedNativeMovementCommandFence.State state;
        private readonly long epoch;
        private readonly long initialOperation;

        internal ObservedNativeMovementLeaseReceipt(
            MovementComponent movement,
            object leaseToken,
            object presentationToken,
            Func<bool> ownerCurrent,
            Func<bool> ownerDetached,
            ObservedNativeMovementCommandFence.State state,
            long epoch,
            long initialOperation)
        {
            Movement = movement;
            LeaseToken = leaseToken;
            PresentationToken = presentationToken;
            OwnerCurrent = ownerCurrent;
            OwnerDetached = ownerDetached;
            this.state = state;
            this.epoch = epoch;
            this.initialOperation = initialOperation;
        }

        internal bool IsCurrent =>
            ObservedNativeMovementCommandFence.IsLeaseReceiptCurrent(this);

        // A lease which never issued a native command can be retired using its
        // untouched admission stamp. Once it has commanded movement, callers
        // must retire the exact last command scope instead.
        internal bool ReleaseOwnership() =>
            ObservedNativeMovementCommandFence.ReleaseUntouchedLease(this);

        internal ObservedNativeMovementCommandFence.State State => state;
        internal long Epoch => epoch;
        internal long InitialOperation => initialOperation;
    }

    // A per-invocation receipt. Dispose only pops the call's thread-local
    // authority frame; it deliberately leaves the durable lease receipt alive.
    internal sealed class ObservedNativeMovementCommandScope : IDisposable
    {
        private readonly ObservedNativeMovementCommandFence.State state;
        private readonly long epoch;
        private readonly long operation;
        private readonly long previousOperation;
        private readonly Func<bool> predicate;
        private readonly bool cleanup;
        private bool disposed;

        internal ObservedNativeMovementCommandScope(
            ObservedNativeMovementLeaseReceipt leaseReceipt,
            ObservedNativeMovementCommandKind kind,
            Func<bool> predicate,
            bool cleanup,
            long operation,
            long previousOperation)
        {
            LeaseReceipt = leaseReceipt;
            Kind = kind;
            this.predicate = predicate;
            this.cleanup = cleanup;
            state = leaseReceipt.State;
            epoch = leaseReceipt.Epoch;
            this.operation = operation;
            this.previousOperation = previousOperation;
        }

        internal ObservedNativeMovementLeaseReceipt LeaseReceipt { get; }
        internal ObservedNativeMovementCommandKind Kind { get; }
        internal bool NativeEntryObserved { get; set; }
        internal bool PendingScopeConsumed { get; set; }
        internal bool IsCleanup => cleanup;
        internal bool IsCurrent =>
            ObservedNativeMovementCommandFence.IsCommandScopeCurrent(this, predicate, state, epoch, operation);

        // Revocation is explicit and generation-bound. An older scope cannot
        // remove a successor command, even if it reuses both token references.
        internal bool ReleaseOwnership() =>
            ObservedNativeMovementCommandFence.ReleaseCommandScope(this, state, epoch, operation);

        // Release-time state restoration remains valid after the active
        // presentation predicate has ended, but only while this exact lease
        // was detached and no successor changed its receipt/operation.
        internal bool ReleaseOwnershipAfterDetach() =>
            ObservedNativeMovementCommandFence.ReleaseDetachedCommandScope(
                this, state, epoch, operation);

        internal long Operation => operation;
        internal long Epoch => epoch;
        internal long PreviousOperation => previousOperation;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            ObservedNativeMovementCommandFence.EndCommandScope(this);
        }
    }

    internal enum ObservedNativeMovementEntryKind
    {
        GoTo,
        FollowTarget,
        StopMovement,
        SetSpeed,
        ChangeMovementState,
        StopImmediate,
        UpdateMovement,
        StopFollowByDelay,
        Unstuck,
        Deserialize,
        CurveMove,
        GoToCompletionCallback,
        RestoreSpeedAfterWalking,
        GoToVector,
        UpdateGoToVector,
        FixedUpdateComponent,
        UpdatePathfinding,
        SetMovementDir,
        OnComplete,
        UpdateFollowing,
        OnCameToLastPoint,
        OnPathFailed
    }

    // Keep these identifiers stable: the installed-IL audit and the exact
    // UpdateFollowing -> GoTo transpiler both bind to this closed callsite set.
    internal enum ObservedNativeMovementContinuationSite
    {
        StopMovementChangeState = 1,
        StopMovementStopImmediate = 2,
        GoToChangeState = 3,
        FollowNearChangeState = 4,
        FollowNearStopImmediate = 5,
        FollowChangeState = 6,
        UpdateFollowingComplete = 7,
        UpdateFollowingChangeState = 8,
        UpdateFollowingStopImmediate = 9,
        UpdateFollowingRefreshGoTo = 10,
        UpdateGoToComplete = 11,
        UpdateGoToChangeState = 12,
        LastPointChangeState = 13,
        LastPointStopImmediate = 14,
        LastPointComplete = 15,
        ChangeStateSetMovementDir = 16,
        ChangeStateUpdateMovement = 17,
        FixedUpdatePathfinding = 18,
        FixedUpdateUpdateMovement = 19,
        UpdateFollowingPathfinding = 20,
        UpdateFollowingSetMovementDirFirst = 21,
        UpdateFollowingSetMovementDirSecond = 22,
        UpdateGoToSetMovementDir = 23,
        UpdatePathfindingSetMovementDirFirst = 24,
        UpdatePathfindingLastPointFirst = 25,
        UpdatePathfindingLastPointSecond = 26,
        StopFollowByDelayUpdateMovement = 27,
        OnPathFailedChangeState = 28,
        GoToCompletionCallbackRestoreSpeed = 29,
        RestoreSpeedSetSpeed = 30,
        UpdatePathfindingSetMovementDirSecond = 31,
        UpdatePathfindingLastPointThird = 32
    }

    internal sealed class ObservedNativeMovementCallCookie
    {
        internal readonly ObservedNativeMovementCommandFence.State State;
        internal readonly ObservedNativeMovementCommandFence.Invocation Invocation;
        internal readonly bool RunOriginal;

        internal ObservedNativeMovementCallCookie(
            ObservedNativeMovementCommandFence.State state,
            ObservedNativeMovementCommandFence.Invocation invocation,
            bool runOriginal)
        {
            State = state;
            Invocation = invocation;
            RunOriginal = runOriginal;
        }
    }

    internal static class ObservedNativeMovementCommandFence
    {
        private const int RequiredPatchCount = 14;
        private static int validatedPatchMask;
        private static int rejectedPatchSet;
        private static int entryPatchSetValidated;
        private static int entryPatchSetRejected;
        private static int nativeStateWriterPatchValidated;
        private static int nativeStateWriterPatchRejected;
        private static int rejectionLogged;
        private static readonly object stateTableSync = new object();
        private static readonly FieldInfo nativeCompletionField = typeof(MovementComponent).GetField(
            "on_complete", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private static readonly ConditionalWeakTable<MovementComponent, State> states =
            new ConditionalWeakTable<MovementComponent, State>();

        [ThreadStatic]
        private static List<ObservedNativeMovementCommandScope> pendingScopes;

        [ThreadStatic]
        private static List<Invocation> invocations;

        [ThreadStatic]
        private static List<CompletionCallbackPermit> completionCallbackPermits;

        internal sealed class State
        {
            internal readonly MovementComponent Movement;
            internal long Epoch;
            internal long OperationSequence;
            internal long CurrentOperation;
            internal bool HasNativeCommandEntry;
            internal ObservedNativeMovementLeaseReceipt Receipt;
            internal bool Invalidated;

            internal State(MovementComponent movement) => Movement = movement;
        }

        internal sealed class Invocation
        {
            internal readonly State State;
            internal readonly ObservedNativeMovementEntryKind Kind;
            internal readonly ObservedNativeMovementCommandScope CommandScope;
            internal readonly long Epoch;
            internal readonly long Operation;
            internal readonly bool Owned;
            internal readonly Invocation Parent;
            internal readonly Delegate ExpectedCompletion;
            internal readonly Func<bool> AdmissionCurrent;

            internal Invocation(
                State state,
                ObservedNativeMovementEntryKind kind,
                ObservedNativeMovementCommandScope commandScope,
                long epoch,
                long operation,
                bool owned,
                Invocation parent = null,
                Delegate expectedCompletion = null,
                Func<bool> admissionCurrent = null)
            {
                State = state;
                Kind = kind;
                CommandScope = commandScope;
                Epoch = epoch;
                Operation = operation;
                Owned = owned;
                Parent = parent;
                ExpectedCompletion = expectedCompletion;
                AdmissionCurrent = admissionCurrent;
            }
        }

        internal static bool NativeContinuationPatchesSupported =>
            Volatile.Read(ref rejectedPatchSet) == 0 &&
            Volatile.Read(ref entryPatchSetRejected) == 0 &&
            Volatile.Read(ref nativeStateWriterPatchRejected) == 0 &&
            Volatile.Read(ref entryPatchSetValidated) == 1 &&
            Volatile.Read(ref nativeStateWriterPatchValidated) == 1 &&
            Volatile.Read(ref validatedPatchMask) == ((1 << RequiredPatchCount) - 1);

        internal static bool NativeStateWriterPatchSupported =>
            Volatile.Read(ref nativeStateWriterPatchRejected) == 0 &&
            Volatile.Read(ref nativeStateWriterPatchValidated) == 1;

        internal static void ReportEntryPatchValidation(bool matched)
        {
            if (!matched)
            {
                Interlocked.Exchange(ref entryPatchSetRejected, 1);
                LogPatchValidationFailureOnce("a native movement command entry target was unavailable");
                return;
            }
            Interlocked.Exchange(ref entryPatchSetValidated, 1);
        }

        // Observer leases are admitted only after the exact installed ProcessDash
        // state stores have been matched and instrumented. A failed target or
        // store contract permanently keeps the observer fence closed.
        internal static void ReportNativeStateWriterPatchValidation(bool matched)
        {
            if (!matched)
            {
                Interlocked.Exchange(ref nativeStateWriterPatchRejected, 1);
                LogPatchValidationFailureOnce(
                    "the installed native movement state-writer target or stores did not match");
                return;
            }
            Interlocked.Exchange(ref nativeStateWriterPatchValidated, 1);
        }

        // Called immediately before an inventoried native state-field store.
        // It does not inspect or compare the value: even a same-value write is a
        // takeover. No state-table entry or per-call object is created when no
        // observer lease owns this exact MovementComponent.
        internal static void ObserveNativeMovementStateWriter(MovementComponent movement)
        {
            if (movement == null || !states.TryGetValue(movement, out State state) ||
                state.Receipt == null || state.Invalidated)
                return;
            Invalidate(state);
        }

        // Harmony calls this from each required transpiler. A missing or
        // mismatched site permanently fails closed for observer command entry;
        // vanilla calls remain unmodified by the command fence.
        internal static void ReportPatchValidation(int patchId, bool matched)
        {
            if (patchId < 0 || patchId >= RequiredPatchCount)
            {
                Interlocked.Exchange(ref rejectedPatchSet, 1);
                LogPatchValidationFailureOnce("an unknown native movement continuation target was rejected");
                return;
            }
            if (!matched)
            {
                Interlocked.Exchange(ref rejectedPatchSet, 1);
                LogPatchValidationFailureOnce("an installed native movement continuation target did not match");
                return;
            }
            int bit = 1 << patchId;
            int observed;
            do
            {
                observed = Volatile.Read(ref validatedPatchMask);
            }
            while (Interlocked.CompareExchange(ref validatedPatchMask, observed | bit, observed) != observed);
        }

        private static void LogPatchValidationFailureOnce(string message)
        {
            if (Interlocked.Exchange(ref rejectionLogged, 1) != 0)
                return;
            try
            {
                GraveyardKeeperCoop.CoopMod.Logger.LogError(
                    "[ObservedMovement] Native command fencing disabled: " + message + ".");
            }
            catch { }
        }

        internal static bool TryRegisterLease(
            MovementComponent movement,
            object leaseToken,
            object presentationToken,
            Func<bool> ownerCurrent,
            Func<bool> ownerDetached,
            out ObservedNativeMovementLeaseReceipt receipt)
        {
            receipt = null;
            if (movement == null || leaseToken == null || presentationToken == null ||
                ownerCurrent == null || ownerDetached == null)
                return false;
            if (!NativeContinuationPatchesSupported)
                return false;

            // Validate before installing anything. Since validation can re-enter,
            // re-check the same state/epoch after it returns.
            State state = GetOrCreateState(movement);
            long startingEpoch = state.Epoch;
            long startingOperationSequence = state.OperationSequence;
            ObservedNativeMovementLeaseReceipt startingReceipt = state.Receipt;
            if (!SafeCurrent(ownerCurrent) || state.Epoch != startingEpoch)
                return false;

            if (state.OperationSequence != startingOperationSequence ||
                !ReferenceEquals(state.Receipt, startingReceipt))
                return false;

            // A successor may replace an existing receipt only during the
            // exact native cleanup call of a predecessor which has detached
            // this component from its lease table. Merely losing actor/session
            // admission never grants successor or cleanup authority.
            if (state.Receipt != null && !state.Invalidated &&
                !CanSupersedeDetachedCleanup(state, state.Receipt, startingEpoch,
                    startingOperationSequence, startingReceipt))
                return false;

            if (state.Epoch != startingEpoch || state.OperationSequence != startingOperationSequence ||
                !ReferenceEquals(state.Receipt, startingReceipt))
                return false;

            if (startingReceipt != null && !state.Invalidated)
            {
                state.Epoch++;
                if (state.Epoch == 0L) state.Epoch++;
                state.OperationSequence++;
                if (state.OperationSequence == 0L) state.OperationSequence++;
            }

            var created = new ObservedNativeMovementLeaseReceipt(
                movement,
                leaseToken,
                presentationToken,
                ownerCurrent,
                ownerDetached,
                state,
                state.Epoch,
                state.OperationSequence);
            state.Receipt = created;
            state.Invalidated = false;
            state.CurrentOperation = 0L;
            state.HasNativeCommandEntry = false;
            receipt = created;
            return true;
        }

        private static bool CanSupersedeDetachedCleanup(
            State state,
            ObservedNativeMovementLeaseReceipt expectedReceipt,
            long expectedEpoch,
            long expectedOperationSequence,
            ObservedNativeMovementLeaseReceipt expectedStateReceipt)
        {
            Invocation invocation = CurrentInvocation(state);
            ObservedNativeMovementCommandScope scope = invocation?.CommandScope;
            if (invocation == null || !invocation.Owned || scope == null ||
                !scope.IsCleanup || !scope.NativeEntryObserved ||
                !ReferenceEquals(scope.LeaseReceipt, expectedReceipt) ||
                !IsInvocationCurrent(invocation) ||
                !SafeCurrent(expectedReceipt.OwnerDetached))
                return false;

            // Owner-detachment validation is a callback boundary. A nested
            // writer or successor may have changed this exact receipt.
            return ReferenceEquals(CurrentInvocation(state), invocation) &&
                ReferenceEquals(state.Receipt, expectedStateReceipt) &&
                state.Epoch == expectedEpoch &&
                state.OperationSequence == expectedOperationSequence &&
                state.CurrentOperation == invocation.Operation &&
                IsInvocationCurrent(invocation);
        }

        internal static bool TryBegin(
            MovementComponent movement,
            object leaseToken,
            object presentationToken,
            ObservedNativeMovementLeaseReceipt receipt,
            Func<bool> ownerCurrent,
            ObservedNativeMovementCommandKind kind,
            out ObservedNativeMovementCommandScope scope)
        {
            return TryBeginCore(movement, leaseToken, presentationToken, receipt,
                ownerCurrent, null, kind, false, out scope);
        }

        internal static bool TryBeginCleanup(
            MovementComponent movement,
            object leaseToken,
            object presentationToken,
            ObservedNativeMovementLeaseReceipt receipt,
            Func<bool> exactRouteStillOwned,
            Func<bool> detachedLocalCurrent,
            ObservedNativeMovementCommandKind kind,
            out ObservedNativeMovementCommandScope scope)
        {
            return TryBeginCore(movement, leaseToken, presentationToken, receipt,
                detachedLocalCurrent, exactRouteStillOwned, kind, true, out scope);
        }

        private static bool TryBeginCore(
            MovementComponent movement,
            object leaseToken,
            object presentationToken,
            ObservedNativeMovementLeaseReceipt receipt,
            Func<bool> predicate,
            Func<bool> entryPredicate,
            ObservedNativeMovementCommandKind kind,
            bool cleanup,
            out ObservedNativeMovementCommandScope scope)
        {
            scope = null;
            if (!NativeContinuationPatchesSupported || movement == null || receipt == null || predicate == null ||
                !ReferenceEquals(receipt.Movement, movement) ||
                !ReferenceEquals(receipt.LeaseToken, leaseToken) ||
                !ReferenceEquals(receipt.PresentationToken, presentationToken) ||
                !IsLeaseReceiptCurrentWithoutPredicate(receipt))
                return false;

            State state = receipt.State;
            long expectedEpoch = state.Epoch;
            long expectedOperation = state.CurrentOperation;
            if (cleanup && !SafeCurrent(receipt.OwnerDetached))
                return false;
            if (!SafeCurrent(predicate) || entryPredicate != null && !SafeCurrent(entryPredicate) ||
                cleanup && !SafeCurrent(receipt.OwnerDetached) ||
                !IsLeaseReceiptCurrentWithoutPredicate(receipt) ||
                state.Epoch != expectedEpoch || state.CurrentOperation != expectedOperation)
                return false;

            long operation = ++state.OperationSequence;
            if (operation == 0L) operation = ++state.OperationSequence;
            state.CurrentOperation = operation;
            var created = new ObservedNativeMovementCommandScope(
                receipt, kind, predicate, cleanup, operation, expectedOperation);
            if (pendingScopes == null)
                pendingScopes = new List<ObservedNativeMovementCommandScope>();
            pendingScopes.Add(created);
            scope = created;
            return true;
        }

        internal static bool IsCurrent(
            MovementComponent movement,
            object leaseToken,
            object presentationToken,
            ObservedNativeMovementLeaseReceipt receipt,
            Func<bool> ownerCurrent)
        {
            return movement != null && receipt != null && ownerCurrent != null &&
                ReferenceEquals(receipt.Movement, movement) &&
                ReferenceEquals(receipt.LeaseToken, leaseToken) &&
                ReferenceEquals(receipt.PresentationToken, presentationToken) &&
                IsLeaseReceiptCurrent(receipt, ownerCurrent);
        }

        internal static ObservedNativeMovementCallCookie EnterNativeCall(
            MovementComponent movement,
            ObservedNativeMovementEntryKind kind)
        {
            return EnterNativeCall(movement, kind, null);
        }

        internal static ObservedNativeMovementCallCookie EnterNativeCall(
            MovementComponent movement,
            ObservedNativeMovementEntryKind kind,
            Func<bool> exactRouteCurrent)
        {
            return EnterNativeCall(movement, kind, exactRouteCurrent, exactRouteCurrent);
        }

        internal static ObservedNativeMovementCallCookie EnterNativeCall(
            MovementComponent movement,
            ObservedNativeMovementEntryKind kind,
            Func<bool> exactNativeRouteCurrent,
            Func<bool> activeAdmissionCurrent)
        {
            if (movement == null || !states.TryGetValue(movement, out State state))
            {
                // Preserve the foreign callee's vanilla tail when a takeover
                // happens re-entrantly inside an older observed invocation.
                // Outside that narrow window this remains an allocation-free
                // no-observer fast path.
                Invocation staleParent = CurrentInvocation(movement);
                if (staleParent == null)
                    return null;
                var unownedShadow = new Invocation(staleParent.State, kind, null,
                    staleParent.State.Epoch, 0L, false, staleParent);
                PushInvocation(unownedShadow);
                return new ObservedNativeMovementCallCookie(
                    staleParent.State, unownedShadow, true);
            }

            Invocation parent = CurrentInvocation(state);
            if (InternalPermit.TryConsume(state, kind, out Invocation internalParent, out bool consumedInternalPermit))
            {
                bool internalOwned = IsInvocationCurrent(internalParent);
                if (!internalOwned && state.Receipt != null && !state.Invalidated)
                    Invalidate(state);
                var continuation = new Invocation(state, kind, null,
                    state.Epoch, internalOwned ? internalParent.Operation : 0L,
                    internalOwned, internalParent, CaptureCompletionCallback(movement, kind));
                PushInvocation(continuation);
                return new ObservedNativeMovementCallCookie(state, continuation, internalOwned);
            }
            if (consumedInternalPermit)
            {
                if (state.Receipt != null && !state.Invalidated)
                    Invalidate(state);
                var rejected = new Invocation(state, kind, null, state.Epoch, 0L, false, parent);
                PushInvocation(rejected);
                return new ObservedNativeMovementCallCookie(state, rejected, false);
            }

            bool hadPending = TryConsumePendingScope(state, kind, out ObservedNativeMovementCommandScope scope,
                out bool pendingMismatch, out bool invalidatePendingMismatch,
                out ObservedNativeMovementCommandScope mismatchedScope);
            if (parent == null && !hadPending && !pendingMismatch && scope == null &&
                exactNativeRouteCurrent != null && activeAdmissionCurrent != null)
            {
                ObservedNativeMovementLeaseReceipt routeReceipt = state.Receipt;
                long routeEpoch = state.Epoch;
                long routeOperation = state.CurrentOperation;
                if (TryEnterRouteInvocation(state, kind, exactNativeRouteCurrent,
                        activeAdmissionCurrent, out Invocation routeInvocation))
                {
                    state.HasNativeCommandEntry = true;
                    PushInvocation(routeInvocation);
                    return new ObservedNativeMovementCallCookie(state, routeInvocation, true);
                }
                // A stale native route or detached presentation is not itself a
                // new command. Suppress only this autonomous continuation and
                // retain the durable local cleanup receipt. If the route
                // predicate re-entered and a foreign writer advanced the epoch,
                // fall through and allow that takeover instead.
                if (ReferenceEquals(state.Receipt, routeReceipt) && !state.Invalidated &&
                    state.Epoch == routeEpoch && state.CurrentOperation == routeOperation &&
                    IsLeaseReceiptCurrentWithoutPredicate(routeReceipt))
                {
                    var suppressed = new Invocation(state, kind, null, routeEpoch,
                        routeOperation, false, parent);
                    PushInvocation(suppressed);
                    return new ObservedNativeMovementCallCookie(state, suppressed, false);
                }

                // The route predicate may re-enter and install a successor.
                // This frame belonged to the old route, so abort it without
                // invalidating or entering the successor's new command.
                var staleContinuation = new Invocation(state, kind, null,
                    routeEpoch, routeOperation, false, parent);
                PushInvocation(staleContinuation);
                return new ObservedNativeMovementCallCookie(state, staleContinuation, false);
            }

            bool owned = hadPending && scope != null &&
                ReferenceEquals(state.Receipt, scope.LeaseReceipt) &&
                !state.Invalidated && state.Epoch == scope.Epoch &&
                state.CurrentOperation == scope.Operation;

            if (owned)
                state.HasNativeCommandEntry = true;

            if (!owned && state.Receipt != null && !state.Invalidated)
            {
                bool exactMismatchedOwner = pendingMismatch && mismatchedScope != null &&
                    ReferenceEquals(state.Receipt, mismatchedScope.LeaseReceipt) &&
                    state.Epoch == mismatchedScope.Epoch &&
                    state.CurrentOperation == mismatchedScope.Operation;
                if (!pendingMismatch || invalidatePendingMismatch && exactMismatchedOwner)
                    Invalidate(state);
            }

            // A stale or mismatched armed manager call must not fall through to
            // vanilla: it would overwrite the command that invalidated it.
            bool runOriginal = !pendingMismatch && (scope == null || owned);
            var invocation = new Invocation(state, kind, owned ? scope : null,
                state.Epoch, owned ? scope.Operation : 0L, owned, parent,
                CaptureCompletionCallback(movement, kind));
            PushInvocation(invocation);
            return new ObservedNativeMovementCallCookie(state, invocation, runOriginal);
        }

        internal static bool TryEnterRouteContinuation(
            MovementComponent movement,
            ObservedNativeMovementEntryKind kind,
            Func<bool> exactNativeRouteCurrent,
            Func<bool> activeAdmissionCurrent,
            out ObservedNativeMovementCallCookie cookie)
        {
            cookie = EnterNativeCall(movement, kind,
                exactNativeRouteCurrent, activeAdmissionCurrent);
            return cookie == null || cookie.RunOriginal;
        }

        internal static ObservedNativeMovementCallCookie EnterGoToCompletionCallback(
            MovementComponent movement,
            object callbackTarget,
            MethodBase callbackMethod)
        {
            if (movement == null || callbackTarget == null || callbackMethod == null ||
                !states.TryGetValue(movement, out State state))
                return EnterNativeCall(movement, ObservedNativeMovementEntryKind.GoToCompletionCallback);

            Invocation parent = CurrentInvocation(state);
            CompletionCallbackPermit completionPermit = TryConsumeCompletionCallbackPermit(
                state, callbackTarget, callbackMethod, parent);
            Delegate expected = parent?.ExpectedCompletion;
            if (completionPermit != null && parent != null && parent.Owned &&
                parent.Kind == ObservedNativeMovementEntryKind.OnComplete &&
                IsInvocationCurrent(parent) && expected != null &&
                ReferenceEquals(expected.Target, callbackTarget) && expected.Method == callbackMethod &&
                ReferenceEquals(completionPermit.Callback, expected))
            {
                var wrapper = new Invocation(state,
                    ObservedNativeMovementEntryKind.GoToCompletionCallback, null,
                    parent.Epoch, parent.Operation, true, parent);
                PushInvocation(wrapper);
                return new ObservedNativeMovementCallCookie(state, wrapper, true);
            }

            // A different/old closure on the same component is not covered by
            // this OnComplete invocation's captured native callback identity.
            if (state.Receipt != null && !state.Invalidated)
                Invalidate(state);
            var unowned = new Invocation(state,
                ObservedNativeMovementEntryKind.GoToCompletionCallback, null,
                state.Epoch, 0L, false, parent);
            PushInvocation(unowned);
            return new ObservedNativeMovementCallCookie(state, unowned, true);
        }

        // The OnComplete transpiler calls this immediately before its exact
        // native TryInvoke call. Only that captured generated callback can
        // consume the one-shot permission at its wrapper entry.
        internal static void TryArmCompletionCallback(
            MovementComponent movement,
            Delegate callback)
        {
            Invocation parent = CurrentInvocation(movement);
            if (parent == null || !parent.Owned ||
                parent.Kind != ObservedNativeMovementEntryKind.OnComplete ||
                !IsInvocationCurrent(parent) || callback == null ||
                !ReferenceEquals(parent.ExpectedCompletion, callback))
                return;

            if (completionCallbackPermits == null)
                completionCallbackPermits = new List<CompletionCallbackPermit>();
            completionCallbackPermits.Add(new CompletionCallbackPermit(parent, callback));
        }

        internal static void ClearCompletionCallbackPermit(MovementComponent movement)
        {
            RemoveCompletionCallbackPermitsForParent(CurrentInvocation(movement));
        }

        private static CompletionCallbackPermit TryConsumeCompletionCallbackPermit(
            State state,
            object callbackTarget,
            MethodBase callbackMethod,
            Invocation currentParent)
        {
            if (completionCallbackPermits == null)
                return null;
            for (int i = completionCallbackPermits.Count - 1; i >= 0; i--)
            {
                CompletionCallbackPermit permit = completionCallbackPermits[i];
                if (!ReferenceEquals(permit.Parent.State, state))
                    continue;
                completionCallbackPermits.RemoveAt(i);
                if (!ReferenceEquals(permit.Parent, currentParent) ||
                    !ReferenceEquals(permit.Callback.Target, callbackTarget) ||
                    permit.Callback.Method != callbackMethod ||
                    !IsInvocationCurrent(permit.Parent))
                    return null;
                return permit;
            }
            return null;
        }

        private static void RemoveCompletionCallbackPermitsForParent(Invocation parent)
        {
            if (completionCallbackPermits == null || parent == null)
                return;
            for (int i = completionCallbackPermits.Count - 1; i >= 0; i--)
                if (ReferenceEquals(completionCallbackPermits[i].Parent, parent))
                    completionCallbackPermits.RemoveAt(i);
        }

        internal static Exception ExitNativeCall(
            ObservedNativeMovementCallCookie cookie,
            Exception exception)
        {
            if (cookie != null && invocations != null)
            {
                int last = invocations.Count - 1;
                if (last >= 0 && ReferenceEquals(invocations[last], cookie.Invocation))
                    invocations.RemoveAt(last);
                else
                    invocations.Remove(cookie.Invocation);
                InternalPermit.RemoveForParent(cookie.Invocation);
                RemoveCompletionCallbackPermitsForParent(cookie.Invocation);
            }
            return exception;
        }

        internal static bool ShouldContinueObservedNativeCall(MovementComponent movement)
        {
            Invocation invocation = CurrentInvocation(movement);
            if (invocation == null || !invocation.Owned)
                return true;
            return IsInvocationCurrent(invocation);
        }

        internal static bool TryArmInternalContinuation(
            MovementComponent movement,
            ObservedNativeMovementEntryKind targetKind,
            ObservedNativeMovementContinuationSite continuationSite)
        {
            Invocation invocation = CurrentInvocation(movement);
            // This branch is injected into vanilla code too. No observer frame
            // (or an explicitly unowned foreign invocation) must preserve the
            // original game path without manufacturing authority.
            if (invocation == null || !invocation.Owned)
                return true;
            if (!IsInvocationCurrent(invocation))
                return false;

            // The site and target pair must be in the closed whitelist. This
            // permit is available only for the immediately following exact
            // call on the same component and thread.
            return InternalPermit.Arm(invocation, targetKind, continuationSite);
        }

        internal static void ObserveContinuationEntry(
            MovementComponent movement,
            ObservedNativeMovementEntryKind kind,
            ref ObservedNativeMovementCallCookie cookie)
        {
            if (cookie == null)
                cookie = EnterNativeCall(movement, kind);
        }

        private static Invocation CurrentInvocation(MovementComponent movement)
        {
            if (movement == null || invocations == null)
                return null;
            for (int i = invocations.Count - 1; i >= 0; i--)
                if (ReferenceEquals(invocations[i].State.Movement, movement))
                    return invocations[i];
            return null;
        }

        private static Invocation CurrentInvocation(State state)
        {
            if (state == null || invocations == null)
                return null;
            for (int i = invocations.Count - 1; i >= 0; i--)
                if (ReferenceEquals(invocations[i].State, state))
                    return invocations[i];
            return null;
        }

        private static bool TryConsumePendingScope(
            State state,
            ObservedNativeMovementEntryKind kind,
            out ObservedNativeMovementCommandScope scope,
            out bool mismatch,
            out bool invalidateMismatch,
            out ObservedNativeMovementCommandScope mismatchedScope)
        {
            scope = null;
            mismatch = false;
            invalidateMismatch = false;
            mismatchedScope = null;
            if (pendingScopes == null)
                return false;
            for (int i = pendingScopes.Count - 1; i >= 0; i--)
            {
                ObservedNativeMovementCommandScope candidate = pendingScopes[i];
                if (!ReferenceEquals(candidate.LeaseReceipt.Movement, state.Movement))
                    continue;
                pendingScopes.RemoveAt(i);
                if (candidate.NativeEntryObserved || !Matches(candidate.Kind, kind))
                {
                    mismatch = true;
                    invalidateMismatch = true;
                    mismatchedScope = candidate;
                    return false;
                }
                // Consume before the re-entrant owner check. A nested native
                // writer must not steal this one-shot call admission. Do not
                // mark native entry until validation succeeds: a rejected
                // prefix never ran the native writer and its enclosing scope
                // must be able to roll back this operation on Dispose.
                candidate.PendingScopeConsumed = true;
                if (!candidate.IsCurrent)
                {
                    candidate.PendingScopeConsumed = false;
                    mismatch = true;
                    mismatchedScope = candidate;
                    return false;
                }
                candidate.PendingScopeConsumed = false;
                candidate.NativeEntryObserved = true;
                scope = candidate;
                return true;
            }
            return false;
        }

        private static void PushInvocation(Invocation invocation)
        {
            if (invocations == null) invocations = new List<Invocation>();
            invocations.Add(invocation);
        }

        private static bool IsInvocationCurrent(Invocation invocation)
        {
            if (!InvocationStampIsCurrent(invocation))
                return false;

            // A manager-issued command is an authorization root of its own.
            // Its exact scope rechecks the originating actor/session/presentation
            // predicate (or detached-cleanup predicate) around callback-capable
            // evaluation. Do not inherit an obsolete enclosing route's authority
            // when a new manager command was deliberately admitted re-entrantly.
            ObservedNativeMovementCommandScope scope = invocation.CommandScope;
            if (scope != null)
                return ReferenceEquals(invocation.State.Receipt, scope.LeaseReceipt) &&
                    scope.Epoch == invocation.Epoch && scope.Operation == invocation.Operation &&
                    scope.IsCurrent && InvocationStampIsCurrent(invocation);

            // Native continuations inherit the exact command/route root that
            // authorized them. A route root retains its supplied active-route
            // predicate so actor/session/world loss aborts callback tails even
            // when no foreign native command has advanced the epoch.
            if (invocation.Parent != null)
                return IsInvocationCurrent(invocation.Parent) && InvocationStampIsCurrent(invocation);

            Func<bool> admissionCurrent = invocation.AdmissionCurrent;
            if (admissionCurrent == null)
                return false;
            if (!SafeCurrent(admissionCurrent))
                return false;
            return InvocationStampIsCurrent(invocation);
        }

        private static bool InvocationStampIsCurrent(Invocation invocation)
        {
            if (invocation == null || !invocation.Owned) return false;
            State state = invocation.State;
            return state != null && !state.Invalidated && state.Receipt != null &&
                ReferenceEquals(state.Receipt.State, state) &&
                state.Epoch == invocation.Epoch &&
                state.CurrentOperation == invocation.Operation &&
                IsLeaseReceiptCurrentWithoutPredicate(state.Receipt);
        }

        private static bool TryEnterRouteInvocation(
            State state,
            ObservedNativeMovementEntryKind kind,
            Func<bool> exactNativeRouteCurrent,
            Func<bool> activeAdmissionCurrent,
            out Invocation invocation)
        {
            invocation = null;
            ObservedNativeMovementLeaseReceipt receipt = state.Receipt;
            if (receipt == null || state.Invalidated ||
                !IsLeaseReceiptCurrentWithoutPredicate(receipt))
                return false;
            long epoch = state.Epoch;
            long operation = state.CurrentOperation;
            Delegate expectedCompletion = CaptureCompletionCallback(state.Movement, kind);
            if (operation == 0L || !SafeCurrent(exactNativeRouteCurrent) ||
                !IsRouteStampCurrent(state, receipt, epoch, operation) ||
                !SafeCurrent(activeAdmissionCurrent) ||
                !IsRouteStampCurrent(state, receipt, epoch, operation) ||
                !SafeCurrent(exactNativeRouteCurrent) ||
                !IsRouteStampCurrent(state, receipt, epoch, operation) ||
                !SafeCurrent(activeAdmissionCurrent) ||
                !IsRouteStampCurrent(state, receipt, epoch, operation) ||
                !ReferenceEquals(state.Receipt, receipt) || state.Invalidated ||
                state.Epoch != epoch || state.CurrentOperation != operation ||
                kind == ObservedNativeMovementEntryKind.OnComplete &&
                    !ReferenceEquals(expectedCompletion, CaptureCompletionCallback(state.Movement, kind)))
                return false;
            invocation = new Invocation(state, kind, null, epoch, operation, true,
                expectedCompletion: expectedCompletion, admissionCurrent: activeAdmissionCurrent);
            return true;
        }

        private static bool IsRouteStampCurrent(
            State state,
            ObservedNativeMovementLeaseReceipt receipt,
            long epoch,
            long operation) =>
            state != null && receipt != null && !state.Invalidated &&
            ReferenceEquals(state.Receipt, receipt) && state.Epoch == epoch &&
            state.CurrentOperation == operation && IsLeaseReceiptCurrentWithoutPredicate(receipt);

        private static Delegate CaptureCompletionCallback(
            MovementComponent movement,
            ObservedNativeMovementEntryKind kind)
        {
            if (kind != ObservedNativeMovementEntryKind.OnComplete ||
                movement == null || nativeCompletionField == null)
                return null;
            try { return nativeCompletionField.GetValue(movement) as Delegate; }
            catch { return null; }
        }

        private static bool Matches(
            ObservedNativeMovementCommandKind expected,
            ObservedNativeMovementEntryKind actual)
        {
            switch (expected)
            {
                case ObservedNativeMovementCommandKind.GoTo:
                    return actual == ObservedNativeMovementEntryKind.GoTo;
                case ObservedNativeMovementCommandKind.FollowTarget:
                    return actual == ObservedNativeMovementEntryKind.FollowTarget;
                case ObservedNativeMovementCommandKind.StopMovement:
                    return actual == ObservedNativeMovementEntryKind.StopMovement;
                case ObservedNativeMovementCommandKind.SetSpeed:
                    return actual == ObservedNativeMovementEntryKind.SetSpeed;
                default:
                    return false;
            }
        }

        internal static void EndCommandScope(ObservedNativeMovementCommandScope scope)
        {
            if (pendingScopes == null || scope == null)
                return;
            pendingScopes.Remove(scope);
            State state = scope.LeaseReceipt.State;
            if (!scope.NativeEntryObserved && !state.Invalidated &&
                ReferenceEquals(state.Receipt, scope.LeaseReceipt) &&
                state.Epoch == scope.Epoch && state.CurrentOperation == scope.Operation)
                state.CurrentOperation = scope.PreviousOperation;
        }

        internal static bool IsLeaseReceiptCurrent(ObservedNativeMovementLeaseReceipt receipt)
        {
            return receipt != null && IsLeaseReceiptCurrent(receipt, receipt.OwnerCurrent);
        }

        private static bool IsLeaseReceiptCurrent(
            ObservedNativeMovementLeaseReceipt receipt,
            Func<bool> predicate)
        {
            if (!IsLeaseReceiptCurrentWithoutPredicate(receipt))
                return false;
            long epoch = receipt.State.Epoch;
            if (!SafeCurrent(predicate))
                return false;
            return IsLeaseReceiptCurrentWithoutPredicate(receipt) &&
                receipt.State.Epoch == epoch;
        }

        private static bool IsLeaseReceiptCurrentWithoutPredicate(
            ObservedNativeMovementLeaseReceipt receipt)
        {
            return receipt != null && !receipt.State.Invalidated &&
                ReferenceEquals(receipt.State.Receipt, receipt) &&
                receipt.State.Epoch == receipt.Epoch;
        }

        internal static bool IsLeaseReceiptCurrentNoCallbacks(
            ObservedNativeMovementLeaseReceipt receipt) =>
            IsLeaseReceiptCurrentWithoutPredicate(receipt);

        internal static bool IsCommandScopeCurrent(
            ObservedNativeMovementCommandScope scope,
            Func<bool> predicate,
            State state,
            long epoch,
            long operation)
        {
            if (scope == null ||
                !scope.NativeEntryObserved && !scope.PendingScopeConsumed ||
                state.Invalidated ||
                !ReferenceEquals(state.Receipt, scope.LeaseReceipt) ||
                state.Epoch != epoch || state.CurrentOperation != operation)
                return false;
            if (scope.IsCleanup && !SafeCurrent(scope.LeaseReceipt.OwnerDetached))
                return false;
            if (!SafeCurrent(predicate))
                return false;
            return (!scope.IsCleanup || SafeCurrent(scope.LeaseReceipt.OwnerDetached)) &&
                !state.Invalidated && ReferenceEquals(state.Receipt, scope.LeaseReceipt) &&
                state.Epoch == epoch && state.CurrentOperation == operation;
        }

        internal static bool ReleaseUntouchedLease(
            ObservedNativeMovementLeaseReceipt receipt)
        {
            if (!IsLeaseReceiptCurrentWithoutPredicate(receipt) ||
                receipt.State.HasNativeCommandEntry || receipt.State.CurrentOperation != 0L)
                return false;
            if (!SafeCurrent(receipt.OwnerDetached) ||
                !IsLeaseReceiptCurrentWithoutPredicate(receipt) ||
                receipt.State.HasNativeCommandEntry || receipt.State.CurrentOperation != 0L)
                return false;
            Clear(receipt.State, receipt);
            return true;
        }

        internal static bool ReleaseCommandScope(
            ObservedNativeMovementCommandScope scope,
            State state,
            long epoch,
            long operation)
        {
            if (scope == null || state.Invalidated ||
                !ReferenceEquals(state.Receipt, scope.LeaseReceipt) ||
                state.Epoch != epoch || state.CurrentOperation != operation ||
                !scope.IsCurrent || state.Invalidated ||
                !ReferenceEquals(state.Receipt, scope.LeaseReceipt) ||
                state.Epoch != epoch || state.CurrentOperation != operation)
                return false;
            Clear(state, scope.LeaseReceipt);
            return true;
        }

        internal static bool ReleaseDetachedCommandScope(
            ObservedNativeMovementCommandScope scope,
            State state,
            long epoch,
            long operation)
        {
            if (scope == null || !scope.NativeEntryObserved || state.Invalidated ||
                !ReferenceEquals(state.Receipt, scope.LeaseReceipt) ||
                state.Epoch != epoch || state.CurrentOperation != operation ||
                !state.HasNativeCommandEntry ||
                !SafeCurrent(scope.LeaseReceipt.OwnerDetached))
                return false;
            if (state.Invalidated || !ReferenceEquals(state.Receipt, scope.LeaseReceipt) ||
                state.Epoch != epoch || state.CurrentOperation != operation ||
                !SafeCurrent(scope.LeaseReceipt.OwnerDetached))
                return false;
            if (state.Invalidated || !ReferenceEquals(state.Receipt, scope.LeaseReceipt) ||
                state.Epoch != epoch || state.CurrentOperation != operation)
                return false;
            Clear(state, scope.LeaseReceipt);
            return true;
        }

        private static void Clear(State state, ObservedNativeMovementLeaseReceipt receipt)
        {
            if (!ReferenceEquals(state.Receipt, receipt))
                return;
            state.Receipt = null;
            state.Invalidated = false;
            state.CurrentOperation = 0L;
            RemoveStateIfCurrent(state);
        }

        private static void Invalidate(State state)
        {
            state.Epoch++;
            if (state.Epoch == 0L) state.Epoch++;
            state.OperationSequence++;
            if (state.OperationSequence == 0L) state.OperationSequence++;
            state.CurrentOperation = 0L;
            state.Invalidated = true;
            RemoveStateIfCurrent(state);
        }

        private static bool SafeCurrent(Func<bool> predicate)
        {
            try { return predicate != null && predicate(); }
            catch { return false; }
        }

        private sealed class CompletionCallbackPermit
        {
            internal readonly Invocation Parent;
            internal readonly Delegate Callback;

            internal CompletionCallbackPermit(Invocation parent, Delegate callback)
            {
                Parent = parent;
                Callback = callback;
            }
        }

        private static State GetOrCreateState(MovementComponent movement)
        {
            lock (stateTableSync)
            {
                if (states.TryGetValue(movement, out State state))
                    return state;
                state = new State(movement);
                states.Add(movement, state);
                return state;
            }
        }

        private static void RemoveStateIfCurrent(State expected)
        {
            if (expected == null)
                return;
            lock (stateTableSync)
            {
                if (states.TryGetValue(expected.Movement, out State current) &&
                    ReferenceEquals(current, expected))
                    states.Remove(expected.Movement);
            }
        }

        private static class InternalPermit
        {
            private static readonly Dictionary<ObservedNativeMovementContinuationSite,
                Tuple<ObservedNativeMovementEntryKind, ObservedNativeMovementEntryKind>> sites =
                new Dictionary<ObservedNativeMovementContinuationSite,
                    Tuple<ObservedNativeMovementEntryKind, ObservedNativeMovementEntryKind>>
                {
                    { ObservedNativeMovementContinuationSite.StopMovementChangeState, Tuple.Create(ObservedNativeMovementEntryKind.StopMovement, ObservedNativeMovementEntryKind.ChangeMovementState) },
                    { ObservedNativeMovementContinuationSite.StopMovementStopImmediate, Tuple.Create(ObservedNativeMovementEntryKind.StopMovement, ObservedNativeMovementEntryKind.StopImmediate) },
                    { ObservedNativeMovementContinuationSite.GoToChangeState, Tuple.Create(ObservedNativeMovementEntryKind.GoTo, ObservedNativeMovementEntryKind.ChangeMovementState) },
                    { ObservedNativeMovementContinuationSite.FollowNearChangeState, Tuple.Create(ObservedNativeMovementEntryKind.FollowTarget, ObservedNativeMovementEntryKind.ChangeMovementState) },
                    { ObservedNativeMovementContinuationSite.FollowNearStopImmediate, Tuple.Create(ObservedNativeMovementEntryKind.FollowTarget, ObservedNativeMovementEntryKind.StopImmediate) },
                    { ObservedNativeMovementContinuationSite.FollowChangeState, Tuple.Create(ObservedNativeMovementEntryKind.FollowTarget, ObservedNativeMovementEntryKind.ChangeMovementState) },
                    { ObservedNativeMovementContinuationSite.UpdateFollowingComplete, Tuple.Create(ObservedNativeMovementEntryKind.UpdateFollowing, ObservedNativeMovementEntryKind.OnComplete) },
                    { ObservedNativeMovementContinuationSite.UpdateFollowingChangeState, Tuple.Create(ObservedNativeMovementEntryKind.UpdateFollowing, ObservedNativeMovementEntryKind.ChangeMovementState) },
                    { ObservedNativeMovementContinuationSite.UpdateFollowingStopImmediate, Tuple.Create(ObservedNativeMovementEntryKind.UpdateFollowing, ObservedNativeMovementEntryKind.StopImmediate) },
                    { ObservedNativeMovementContinuationSite.UpdateFollowingRefreshGoTo, Tuple.Create(ObservedNativeMovementEntryKind.UpdateFollowing, ObservedNativeMovementEntryKind.GoTo) },
                    { ObservedNativeMovementContinuationSite.UpdateGoToComplete, Tuple.Create(ObservedNativeMovementEntryKind.UpdateGoToVector, ObservedNativeMovementEntryKind.OnComplete) },
                    { ObservedNativeMovementContinuationSite.UpdateGoToChangeState, Tuple.Create(ObservedNativeMovementEntryKind.UpdateGoToVector, ObservedNativeMovementEntryKind.ChangeMovementState) },
                    { ObservedNativeMovementContinuationSite.LastPointChangeState, Tuple.Create(ObservedNativeMovementEntryKind.OnCameToLastPoint, ObservedNativeMovementEntryKind.ChangeMovementState) },
                    { ObservedNativeMovementContinuationSite.LastPointStopImmediate, Tuple.Create(ObservedNativeMovementEntryKind.OnCameToLastPoint, ObservedNativeMovementEntryKind.StopImmediate) },
                    { ObservedNativeMovementContinuationSite.LastPointComplete, Tuple.Create(ObservedNativeMovementEntryKind.OnCameToLastPoint, ObservedNativeMovementEntryKind.OnComplete) },
                    { ObservedNativeMovementContinuationSite.ChangeStateSetMovementDir, Tuple.Create(ObservedNativeMovementEntryKind.ChangeMovementState, ObservedNativeMovementEntryKind.SetMovementDir) },
                    { ObservedNativeMovementContinuationSite.ChangeStateUpdateMovement, Tuple.Create(ObservedNativeMovementEntryKind.ChangeMovementState, ObservedNativeMovementEntryKind.UpdateMovement) },
                    { ObservedNativeMovementContinuationSite.FixedUpdatePathfinding, Tuple.Create(ObservedNativeMovementEntryKind.FixedUpdateComponent, ObservedNativeMovementEntryKind.UpdatePathfinding) },
                    { ObservedNativeMovementContinuationSite.FixedUpdateUpdateMovement, Tuple.Create(ObservedNativeMovementEntryKind.FixedUpdateComponent, ObservedNativeMovementEntryKind.UpdateMovement) },
                    { ObservedNativeMovementContinuationSite.UpdateFollowingPathfinding, Tuple.Create(ObservedNativeMovementEntryKind.UpdateFollowing, ObservedNativeMovementEntryKind.UpdatePathfinding) },
                    { ObservedNativeMovementContinuationSite.UpdateFollowingSetMovementDirFirst, Tuple.Create(ObservedNativeMovementEntryKind.UpdateFollowing, ObservedNativeMovementEntryKind.SetMovementDir) },
                    { ObservedNativeMovementContinuationSite.UpdateFollowingSetMovementDirSecond, Tuple.Create(ObservedNativeMovementEntryKind.UpdateFollowing, ObservedNativeMovementEntryKind.SetMovementDir) },
                    { ObservedNativeMovementContinuationSite.UpdateGoToSetMovementDir, Tuple.Create(ObservedNativeMovementEntryKind.UpdateGoToVector, ObservedNativeMovementEntryKind.SetMovementDir) },
                    { ObservedNativeMovementContinuationSite.GoToCompletionCallbackRestoreSpeed, Tuple.Create(ObservedNativeMovementEntryKind.GoToCompletionCallback, ObservedNativeMovementEntryKind.RestoreSpeedAfterWalking) },
                    { ObservedNativeMovementContinuationSite.RestoreSpeedSetSpeed, Tuple.Create(ObservedNativeMovementEntryKind.RestoreSpeedAfterWalking, ObservedNativeMovementEntryKind.SetSpeed) },
                    { ObservedNativeMovementContinuationSite.UpdatePathfindingSetMovementDirFirst, Tuple.Create(ObservedNativeMovementEntryKind.UpdatePathfinding, ObservedNativeMovementEntryKind.SetMovementDir) },
                    { ObservedNativeMovementContinuationSite.UpdatePathfindingSetMovementDirSecond, Tuple.Create(ObservedNativeMovementEntryKind.UpdatePathfinding, ObservedNativeMovementEntryKind.SetMovementDir) },
                    { ObservedNativeMovementContinuationSite.UpdatePathfindingLastPointFirst, Tuple.Create(ObservedNativeMovementEntryKind.UpdatePathfinding, ObservedNativeMovementEntryKind.OnCameToLastPoint) },
                    { ObservedNativeMovementContinuationSite.UpdatePathfindingLastPointSecond, Tuple.Create(ObservedNativeMovementEntryKind.UpdatePathfinding, ObservedNativeMovementEntryKind.OnCameToLastPoint) },
                    { ObservedNativeMovementContinuationSite.UpdatePathfindingLastPointThird, Tuple.Create(ObservedNativeMovementEntryKind.UpdatePathfinding, ObservedNativeMovementEntryKind.OnCameToLastPoint) },
                    { ObservedNativeMovementContinuationSite.StopFollowByDelayUpdateMovement, Tuple.Create(ObservedNativeMovementEntryKind.StopFollowByDelay, ObservedNativeMovementEntryKind.UpdateMovement) },
                    { ObservedNativeMovementContinuationSite.OnPathFailedChangeState, Tuple.Create(ObservedNativeMovementEntryKind.OnPathFailed, ObservedNativeMovementEntryKind.ChangeMovementState) }
                };

            [ThreadStatic]
            private static List<InternalPermitEntry> entries;

            internal static bool Arm(
                Invocation parent,
                ObservedNativeMovementEntryKind target,
                ObservedNativeMovementContinuationSite site)
            {
                if (!sites.TryGetValue(site, out Tuple<ObservedNativeMovementEntryKind, ObservedNativeMovementEntryKind> pair) ||
                    pair.Item1 != parent.Kind || pair.Item2 != target || !IsInvocationCurrent(parent))
                    return false;
                if (entries == null) entries = new List<InternalPermitEntry>();
                entries.Add(new InternalPermitEntry(parent, target, site));
                return true;
            }

            internal static bool TryConsume(
                State state,
                ObservedNativeMovementEntryKind target,
                out Invocation parent,
                out bool consumed)
            {
                parent = null;
                consumed = false;
                if (entries == null || entries.Count == 0) return false;
                int index = entries.Count - 1;
                InternalPermitEntry entry = entries[index];
                if (!ReferenceEquals(entry.Parent.State, state)) return false;
                entries.RemoveAt(index);
                consumed = true;
                if (entry.Target != target || !IsInvocationCurrent(entry.Parent)) return false;
                parent = entry.Parent;
                return true;
            }

            internal static void RemoveForParent(Invocation parent)
            {
                if (entries == null || parent == null) return;
                for (int i = entries.Count - 1; i >= 0; i--)
                    if (ReferenceEquals(entries[i].Parent, parent))
                        entries.RemoveAt(i);
            }

            private sealed class InternalPermitEntry
            {
                internal readonly Invocation Parent;
                internal readonly ObservedNativeMovementEntryKind Target;
                internal readonly ObservedNativeMovementContinuationSite Site;

                internal InternalPermitEntry(Invocation parent, ObservedNativeMovementEntryKind target,
                    ObservedNativeMovementContinuationSite site)
                {
                    Parent = parent;
                    Target = target;
                    Site = site;
                }
            }
        }
    }
}
