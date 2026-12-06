using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer.Progression
{
    /// <summary>
    /// Immutable capability for one exact remote presentation to use the one
    /// local camera. Identity comparisons use the retained objects themselves;
    /// no peer-only or wire-level token is inferred at cleanup time.
    /// </summary>
    internal sealed class ObserverCameraPresentationToken
    {
        internal ObserverCameraPresentationToken(
            object presentation,
            object actorAdmission,
            ulong senderSteamId,
            object presentationSession,
            object onlineSession,
            object gameInstance,
            object saveIdentity,
            object saveSlotIdentity,
            ulong localSessionGeneration,
            object worldGenerationTransport,
            object worldGenerationNamespace,
            ulong worldGenerationId,
            object worldIdentity,
            object worldRoot,
            object localAvatar,
            object localCharacter,
            object remoteAvatar,
            object cameraController)
        {
            Presentation = presentation;
            ActorAdmission = actorAdmission;
            SenderSteamId = senderSteamId;
            PresentationSession = presentationSession;
            OnlineSession = onlineSession;
            GameInstance = gameInstance;
            SaveIdentity = saveIdentity;
            SaveSlotIdentity = saveSlotIdentity;
            LocalSessionGeneration = localSessionGeneration;
            WorldGenerationTransport = worldGenerationTransport;
            WorldGenerationNamespace = worldGenerationNamespace;
            WorldGenerationId = worldGenerationId;
            WorldIdentity = worldIdentity;
            WorldRoot = worldRoot;
            LocalAvatar = localAvatar;
            LocalCharacter = localCharacter;
            RemoteAvatar = remoteAvatar;
            CameraController = cameraController;
        }

        internal object Presentation { get; }
        internal object ActorAdmission { get; }
        internal ulong SenderSteamId { get; }
        internal object PresentationSession { get; }
        internal object OnlineSession { get; }
        internal object GameInstance { get; }
        internal object SaveIdentity { get; }
        internal object SaveSlotIdentity { get; }
        internal ulong LocalSessionGeneration { get; }
        internal object WorldGenerationTransport { get; }
        internal object WorldGenerationNamespace { get; }
        internal ulong WorldGenerationId { get; }
        internal object WorldIdentity { get; }
        internal object WorldRoot { get; }
        internal object LocalAvatar { get; }
        internal object LocalCharacter { get; }
        internal object RemoteAvatar { get; }
        internal object CameraController { get; }
    }

    /// <summary>
    /// Owns a single local camera lease and observes native camera mutations.
    /// All release paths detach the exact record before invoking native methods
    /// or session callbacks, so stale cleanup cannot restore a successor.
    /// </summary>
    internal sealed class ObserverCameraLeaseOwner
    {
        private const float MaximumCameraDuration = 30f;
        private const int MaximumRetainedFallbacksPerWorld = 24;
        private const int MaximumRetainedFallbacksTotal = 96;

        [ThreadStatic]
        private static List<RootCameraPermit> rootPermits;
        [ThreadStatic]
        private static List<NativeCameraInvocation> nativeInvocations;
        [ThreadStatic]
        private static List<OwnedCameraBroadcastSuppression> ownedCameraBroadcastSuppressions;

        private readonly List<RetainedFallback> retainedFallbacks =
            new List<RetainedFallback>();
        // One record per peer whose presentation was refused the native lease.
        // The first presentation keeps the lease; a record is never promoted to
        // it here, and it ends with its peer or with the session.
        private readonly Dictionary<ulong, ObserverCameraPresentationToken> peerRecords =
            new Dictionary<ulong, ObserverCameraPresentationToken>();
        private ObserverCameraNativeBindings bindings;
        private CameraLease currentLease;
        private bool localRestoreInProgress;
        private bool nativeContinuationInvalidated;

        internal bool IsReady => bindings != null && !nativeContinuationInvalidated;
        internal bool HasActiveLease => currentLease != null || localRestoreInProgress;
        internal int PeerRecordCount => peerRecords.Count;
        internal bool HasPeerRecord(ulong steamId) => peerRecords.ContainsKey(steamId);
        internal bool HoldsNativeLease(ulong steamId) =>
            currentLease != null && currentLease.Token.SenderSteamId == steamId;

        internal bool TryCaptureNativeController(out object controller)
        {
            controller = null;
            if (!IsReady ||
                !bindings.TryCaptureState(out ObserverCameraNativeState state))
            {
                return false;
            }
            controller = state.Controller;
            return controller != null;
        }

        internal void Initialize(ObserverCameraNativeBindings nativeBindings)
        {
            bindings = nativeBindings;
            nativeContinuationInvalidated = false;
        }

        /// <summary>
        /// A later Harmony regeneration with an unsupported native IL shape
        /// must close observer ownership without attempting camera cleanup
        /// through the now-untrusted native continuation surface.
        /// </summary>
        internal void DisableForInvalidNativeContinuation()
        {
            if (nativeContinuationInvalidated)
                return;

            nativeContinuationInvalidated = true;
            peerRecords.Clear();
            CameraLease lease = currentLease;
            if (lease == null)
                return;

            currentLease = null;
            lease.Active = false;
            if (lease.FallbackTarget != null)
                RetainFallback(lease.Token.WorldIdentity, lease.FallbackTarget);
            try
            {
                lease.OnRevoked?.Invoke();
            }
            catch
            {
                // Closing camera ownership must remain non-throwing inside a
                // Harmony transpiler callback, even if its consumer is stale.
            }
        }

        internal bool ShouldRunOwnedNativeContinuation(int continuationId)
        {
            if (bindings == null)
                return true;

            MethodInfo expectedMethod = continuationId == 0
                ? bindings.GetMethod("StoreCameraTargets")
                : continuationId == 1
                    ? bindings.GetMethod("RestoreCameraTargets")
                    : continuationId == 2
                        ? bindings.GetMethod("CameraFlyTo")
                        : continuationId == 3
                            ? bindings.GetMethod("CameraFlyBack")
                            : null;
            if (expectedMethod == null)
                return false;

            List<NativeCameraInvocation> frames = GetNativeInvocations();
            if (frames.Count == 0)
                return true;

            NativeCameraInvocation frame = frames[frames.Count - 1];
            if (nativeContinuationInvalidated)
            {
                // A continuation already on the stack when a later rewrite
                // failed must not resume an obsolete owned write. Unowned
                // native callbacks retain their original behavior.
                return !frame.IsOwned || !SameMethod(frame.Method, expectedMethod);
            }
            if (!SameMethod(frame.Method, expectedMethod) || !frame.IsOwned)
                return true;
            if (frame.BodyRejected || frame.RootPermit?.Rejected == true)
                return false;
            if (frame.IsCleanup)
            {
                if (!frame.Lease.DetachedCleanupAuthorized ||
                    !frame.Lease.CleanupStillCurrent ||
                    currentLease != null ||
                    !MayRestoreDetachedLocalState(frame.Lease))
                {
                    return false;
                }

                if (continuationId == 3)
                {
                    return bindings.TryCaptureState(out ObserverCameraNativeState current) &&
                           bindings.MatchesState(frame.BaselineNativeState, current);
                }
                if (continuationId == 1)
                    return CanContinueDetachedRestore(frame, out _);
                return true;
            }
            return ReferenceEquals(currentLease, frame.Lease) &&
                   MayRestoreDetachedLocalState(frame.Lease);
        }

        internal bool ShouldRunNativeBody(
            MethodBase method,
            object instance,
            object[] arguments)
        {
            List<NativeCameraInvocation> frames = GetNativeInvocations();
            List<RootCameraPermit> permits = GetRootPermits();
            RootCameraPermit pendingRoot = permits.Count == 0
                ? null
                : permits[permits.Count - 1];
            if (pendingRoot != null &&
                !pendingRoot.Consumed &&
                SameMethod(pendingRoot.Method, method) &&
                ReferenceEquals(pendingRoot.Instance, instance) &&
                SameMethod(
                    GetDirectManagedCaller(method, pendingRoot.Callsite),
                    pendingRoot.Callsite))
            {
                bool exactRootFrame = frames.Count > 0 &&
                    frames[frames.Count - 1].IsRoot &&
                    ReferenceEquals(frames[frames.Count - 1].RootPermit, pendingRoot) &&
                    SameMethod(frames[frames.Count - 1].Method, method) &&
                    ReferenceEquals(frames[frames.Count - 1].Instance, instance);
                if (!exactRootFrame || !pendingRoot.MatchesArguments(arguments))
                {
                    pendingRoot.Rejected = true;
                    if (frames.Count > 0 &&
                        frames[frames.Count - 1].IsOwned &&
                        ReferenceEquals(
                            frames[frames.Count - 1].RootPermit,
                            pendingRoot))
                    {
                        RejectOwnedBody(frames[frames.Count - 1]);
                    }
                    return false;
                }
            }

            if (frames.Count == 0)
                return true;

            NativeCameraInvocation frame = frames[frames.Count - 1];
            if (!SameMethod(frame.Method, method))
            {
                // A body guard for another method must never reject the
                // unrelated top frame. This mismatch is unreachable for the
                // validated Harmony path, but stays fail-closed if an owned
                // frame is unexpectedly on top.
                return !frame.IsOwned;
            }
            if (!ReferenceEquals(frame.Instance, instance))
            {
                if (!frame.IsOwned)
                    return true;
                RejectOwnedBody(frame);
                return false;
            }
            if (!frame.IsOwned)
                return true;

            bool allowed = !nativeContinuationInvalidated &&
                           !frame.BodyRejected &&
                           frame.RootPermit?.Rejected != true &&
                           frame.MatchesArguments(arguments);
            if (frame.IsRoot)
            {
                allowed = allowed && frame.RootPermit != null &&
                          frame.RootPermit.Consumed &&
                          !frame.RootPermit.Rejected &&
                          SameMethod(frame.RootPermit.Method, method) &&
                          ReferenceEquals(frame.RootPermit.Instance, instance) &&
                          frame.RootPermit.MatchesArguments(arguments);
            }

            if (frame.IsCleanup)
            {
                allowed = allowed && frame.Lease.DetachedCleanupAuthorized &&
                          frame.Lease.CleanupStillCurrent &&
                          currentLease == null &&
                          MayRestoreDetachedLocalState(frame.Lease);
            }
            else
            {
                allowed = allowed &&
                          ReferenceEquals(currentLease, frame.Lease) &&
                          MayRestoreDetachedLocalState(frame.Lease);
            }

            if (allowed)
                return true;

            RejectOwnedBody(frame);
            return false;
        }

        internal bool ShouldRunUnclassifiedNativeBody()
        {
            List<NativeCameraInvocation> frames = GetNativeInvocations();
            if (frames.Count == 0)
                return true;
            NativeCameraInvocation frame = frames[frames.Count - 1];
            if (!frame.IsOwned)
                return true;
            RejectOwnedBody(frame);
            return false;
        }

        private static void RejectOwnedBody(NativeCameraInvocation frame)
        {
            if (frame == null || !frame.IsOwned)
                return;
            frame.BodyRejected = true;
            if (frame.RootPermit != null)
                frame.RootPermit.Rejected = true;
            if (frame.IsCleanup)
                frame.Lease.CleanupStillCurrent = false;
        }

        private static bool SameMethod(MethodBase left, MethodBase right) =>
            left != null && right != null && left.Equals(right);

        internal bool CanCreateFallback(object worldIdentity)
        {
            PruneDestroyedFallbacks();
            if (retainedFallbacks.Count >= MaximumRetainedFallbacksTotal)
                return false;

            int worldCount = 0;
            for (int i = 0; i < retainedFallbacks.Count; i++)
            {
                if (ReferenceEquals(
                        retainedFallbacks[i].WorldIdentity,
                        worldIdentity))
                {
                    worldCount++;
                }
            }
            if (currentLease?.FallbackTarget != null &&
                ReferenceEquals(currentLease.Token.WorldIdentity, worldIdentity))
            {
                worldCount++;
            }

            return worldCount < MaximumRetainedFallbacksPerWorld;
        }

        internal bool TryApply(
            ObserverCameraPresentationToken token,
            Transform target,
            Vector3 fallbackPosition,
            float duration,
            Func<bool> isTokenCurrent,
            Func<bool> mayRestoreLocally,
            Action onRevoked,
            out string error)
        {
            error = null;
            if (!IsReady || localRestoreInProgress)
            {
                error = !IsReady
                    ? "Required native camera hooks are unavailable"
                    : "Local camera restoration is already in progress";
                return false;
            }
            if (token == null || isTokenCurrent == null ||
                !IsFinite(duration) || duration < 0f ||
                duration > MaximumCameraDuration ||
                (target == null
                    ? !IsSafeCameraPosition(fallbackPosition)
                    : target == null || !IsSafeCameraPosition(target.position)))
            {
                error = "Remote camera request failed bounded input validation";
                return false;
            }
            if (!isTokenCurrent())
            {
                CameraLease held = currentLease;
                if (held != null && ReferenceEquals(held.Token, token) &&
                    bindings != null &&
                    bindings.StillMatches(held.ExpectedNativeState))
                {
                    Release(
                        held.Token,
                        held.MayRestoreLocally,
                        "remote actor admission expired before camera command");
                }
                error = "Remote camera presentation is no longer current";
                return false;
            }

            if (HasAnyNativeInvocation())
            {
                error = "Camera command reentered an active native camera call";
                return false;
            }

            CameraLease firstLease = currentLease;
            if (firstLease != null && firstLease.Token.SenderSteamId != token.SenderSteamId)
            {
                // The first presentation keeps the one native lease while it is
                // current. A later peer keeps its record and is refused native
                // play. Nothing is promoted when the first one ends.
                if (!firstLease.IsTokenCurrent())
                {
                    // The first presentation is no longer selected, so its lease
                    // is detached exactly as a replaced presentation always was.
                    // The request then takes the lease as it did before.
                    Detach(firstLease, "selected remote camera presentation changed", true);
                }
                if (currentLease != null)
                {
                    peerRecords[token.SenderSteamId] = token;
                    error = "Another remote camera presentation holds the native camera lease";
                    return false;
                }
            }

            CameraLease previous = currentLease;
            if (previous != null && !ReferenceEquals(previous.Token, token))
            {
                Detach(previous, "selected remote camera presentation changed", true);
                previous = null;
            }

            CameraLease lease = currentLease;
            bool createdLease = false;
            if (lease != null)
            {
                if (!ReferenceEquals(lease.Token, token) ||
                    !lease.IsTokenCurrent() ||
                    !bindings.StillMatches(lease.ExpectedNativeState))
                {
                    if (ReferenceEquals(lease.Token, token) &&
                        bindings.StillMatches(lease.ExpectedNativeState))
                    {
                        Release(
                            lease.Token,
                            lease.MayRestoreLocally,
                            "remote actor admission expired");
                    }
                    else
                    {
                        Detach(lease, "remote camera ownership validation expired", true);
                    }
                    error = "Remote camera lease expired before the next command";
                    return false;
                }
            }
            else
            {
                if (!bindings.TryCaptureState(out ObserverCameraNativeState initial) ||
                    !ReferenceEquals(initial.Controller, token.CameraController))
                {
                    error = "Current native camera controller could not be bound";
                    return false;
                }

                lease = new CameraLease(
                    token,
                    isTokenCurrent,
                    mayRestoreLocally,
                    onRevoked,
                    initial);
                currentLease = lease;
                createdLease = true;
                peerRecords.Remove(token.SenderSteamId);
            }

            Transform previousActiveTarget = lease.ActiveTarget;
            GameObject previousFallbackTarget = lease.FallbackTarget;
            bool activeFallbackPositionChanged = false;

            if (target == null)
            {
                if (lease.FallbackTarget == null)
                {
                    if (ResolveWorldRootTransform(token.WorldRoot) == null)
                    {
                        if (ReferenceEquals(currentLease, lease))
                            Detach(lease, "world-scoped fallback parent unavailable", true);
                        error = "Remote camera fallback requires the captured local world root";
                        return false;
                    }
                    if (!CanCreateFallback(token.WorldIdentity))
                    {
                        if (ReferenceEquals(currentLease, lease))
                            Detach(lease, "fallback target retention bound reached", true);
                        error = "Remote camera fallback retention limit reached";
                        return false;
                    }

                    try
                    {
                        lease.FallbackTarget = CreateFallbackTarget(
                            token.WorldIdentity);
                        if (lease.FallbackTarget == null)
                        {
                            Detach(lease, "fallback target creation failed", true);
                            error = "Remote camera fallback target could not be created";
                            return false;
                        }
                        Transform parent = ResolveWorldRootTransform(token.WorldRoot);
                        if (parent == null)
                            throw new InvalidOperationException(
                                "Captured local world root is not a Unity transform owner");
                        lease.FallbackTarget.transform.SetParent(parent, false);
                        if (!IsLeaseStillApplicable(lease))
                        {
                            error = "Remote camera presentation changed during fallback creation";
                            return false;
                        }
                        lease.FallbackTarget.transform.position = fallbackPosition;
                        if (!IsLeaseStillApplicable(lease))
                        {
                            error = "Remote camera presentation changed during fallback placement";
                            return false;
                        }
                    }
                    catch (Exception ex)
                    {
                        Detach(lease, "fallback target creation failed", true);
                        error = ex.Message;
                        return false;
                    }
                }
                if (previousFallbackTarget != null &&
                    ReferenceEquals(lease.FallbackTarget, previousFallbackTarget))
                {
                    Vector3 previousPosition = previousFallbackTarget.transform.position;
                    activeFallbackPositionChanged =
                        previousPosition.x != fallbackPosition.x ||
                        previousPosition.y != fallbackPosition.y ||
                        previousPosition.z != fallbackPosition.z;
                }
                lease.FallbackTarget.transform.position = fallbackPosition;
                if (!IsLeaseStillApplicable(lease))
                {
                    error = "Remote camera presentation changed during fallback placement";
                    return false;
                }
                target = lease.FallbackTarget.transform;
            }
            else
            {
                // The previous fallback remains scene-owned because native
                // camera target lists/coroutines may still retain its transform.
                lease.FallbackTarget = null;
            }

            // Unity parenting and transform mutation can synchronously invoke
            // hierarchy callbacks. A callback may install a successor lease;
            // never let a stale factory resume into CameraFlyTo afterward.
            if (!IsLeaseStillApplicable(lease))
            {
                error = "Remote camera presentation changed before native takeover";
                return false;
            }

            lease.ActiveTarget = target;
            try
            {
                if (!InvokeOwnedFlyTo(lease, target, duration))
                {
                    if (ReferenceEquals(currentLease, lease))
                    {
                        bool nativeStateUnchanged =
                            bindings.TryCaptureState(
                                out ObserverCameraNativeState unchanged) &&
                            bindings.MatchesState(
                                lease.ExpectedNativeState,
                                unchanged);
                        if (nativeStateUnchanged && lease.PartialRootNeedsRestore)
                        {
                            // The exact owned AddToCameraTargets parent cleared
                            // the active list before its live-argument leaf
                            // guard refused ProCamera2D.AddCameraTarget. Its
                            // final snapshot is the only state this lease may
                            // safely restore; do not treat that partial write
                            // as an unchanged first lease.
                            Release(
                                lease.Token,
                                lease.MayRestoreLocally,
                                "owned camera target child was refused after the parent cleared targets");
                        }
                        else if (createdLease && nativeStateUnchanged)
                        {
                            // No native command ran, so do not turn a
                            // recoverable prefix rejection into a presentation
                            // revocation or an owned camera lease.
                            currentLease = null;
                            lease.Active = false;
                            if (lease.FallbackTarget != null)
                            {
                                RetainFallback(
                                    lease.Token.WorldIdentity,
                                    lease.FallbackTarget);
                            }
                        }
                        else if (!createdLease && nativeStateUnchanged &&
                                 activeFallbackPositionChanged)
                        {
                            // The active fallback already moved before the
                            // native root was refused. End only this exact
                            // owned presentation through its detached local
                            // cleanup authority; do not claim the prior view
                            // remained unchanged.
                            Release(
                                lease.Token,
                                lease.MayRestoreLocally,
                                "active fallback moved before the camera root was refused");
                        }
                        else if (!createdLease && nativeStateUnchanged)
                        {
                            // A rejected command must not replace the active
                            // target metadata for an existing lease when the
                            // native camera itself remained unchanged.
                            lease.ActiveTarget = previousActiveTarget;
                            lease.FallbackTarget = previousFallbackTarget;
                        }
                        else
                        {
                            Detach(
                                lease,
                                "native camera state changed around a rejected root",
                                true);
                        }
                    }
                    error = "Owned camera root was not admitted or completed";
                    return false;
                }
                if (!ReferenceEquals(currentLease, lease))
                {
                    error = "Native camera work took ownership during the remote command";
                    return false;
                }
                if (!isTokenCurrent() ||
                    !bindings.TryCaptureState(out ObserverCameraNativeState updated) ||
                    !ReferenceEquals(updated.Controller, token.CameraController) ||
                    !bindings.MatchesState(lease.ExpectedNativeState, updated))
                {
                    Detach(lease, "native camera state changed during remote command", true);
                    error = "Native camera state changed during the remote command";
                    return false;
                }

                lease.ExpectedNativeState = updated;
                return true;
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(currentLease, lease))
                    Detach(lease, "remote camera call failed", true);
                error = ex.Message;
                return false;
            }
        }

        internal void Release(
            ObserverCameraPresentationToken token,
            Func<bool> mayRestore,
            string reason)
        {
            CameraLease lease = currentLease;
            if (lease == null || token == null ||
                !ReferenceEquals(lease.Token, token))
            {
                return;
            }

            if (HasNativeInvocationForLease(lease))
            {
                lease.RestoreAfterRoot = true;
                lease.PendingRestorePredicate = mayRestore ?? lease.MayRestoreLocally;
                lease.PendingRestoreReason = reason;
                return;
            }

            // Relinquish first. CameraFlyBack may schedule native callbacks or
            // re-enter this feature; none may recover this lease by actor ID.
            currentLease = null;
            lease.Active = false;
            if (lease.FallbackTarget != null)
                RetainFallback(lease.Token.WorldIdentity, lease.FallbackTarget);

            if (localRestoreInProgress)
                return;

            // Lock observer acquisition before running even the detached
            // cleanup predicate. Predicates and native property access can
            // re-enter synchronously; neither may install a successor that
            // this stale cleanup then flies back over.
            localRestoreInProgress = true;
            bool mayRestoreExactLocalState = false;
            try
            {
                mayRestoreExactLocalState = mayRestore != null &&
                    mayRestore() &&
                    bindings != null &&
                    bindings.StillMatches(lease.ExpectedNativeState);
            }
            catch
            {
                mayRestoreExactLocalState = false;
            }
            if (!mayRestoreExactLocalState)
            {
                localRestoreInProgress = false;
                return;
            }

            try
            {
                lease.DetachedCleanupAuthorized = true;
                lease.CleanupStillCurrent = true;
                lease.CleanupRestoreCompleted = false;
                lease.CleanupExpectedState = lease.ExpectedNativeState;
                InvokeOwnedCameraFlyBack(lease);
                if (lease.FallbackTarget != null)
                    RetainFallback(lease.Token.WorldIdentity, lease.FallbackTarget);
            }
            catch
            {
                // A failed restore has no remaining authority to retry later.
            }
            finally
            {
                localRestoreInProgress = false;
            }
        }

        internal bool ObserveNativeMutation(
            MethodBase method,
            object instance,
            object[] arguments,
            out ObserverCameraNativePatchState patchState)
        {
            patchState = null;
            if (bindings == null)
                return true;

            if (nativeContinuationInvalidated)
            {
                if (IsObsoleteOwnedRootCall(method, instance, arguments) ||
                    IsObsoleteOwnedChildContinuation(method, instance, arguments))
                    return false;

                // Every native entry is an admission barrier, including
                // ordinary calls made with no owner. These frames capture no
                // controller or target state and confer no ownership permits.
                NativeCameraInvocation invalidatedFrame =
                    CreateInvocation(null, method, instance, arguments, false);
                GetNativeInvocations().Add(invalidatedFrame);
                patchState = new ObserverCameraNativePatchState(this, invalidatedFrame);
                return true;
            }

            CameraLease lease = currentLease;
            if (lease != null &&
                TryConsumeOwnedNativeCall(lease, method, instance, arguments, out patchState))
            {
                // Complete an exact, already-authorized native call even if
                // actor admission expires inside it. Its finalizer records the
                // permitted mutation before attempting detached local cleanup.
                return true;
            }

            if (TryConsumeDetachedCleanupCall(
                    method,
                    instance,
                    arguments,
                    out patchState))
            {
                return true;
            }

            if (IsObsoleteOwnedRootCall(method, instance, arguments) ||
                IsObsoleteOwnedChildContinuation(method, instance, arguments))
            {
                return false;
            }

            // Install the barrier before revocation callbacks run. A callback
            // may synchronously try to acquire another observer lease, but it
            // must not replace the camera while this native method is active.
            NativeCameraInvocation foreignFrame =
                CreateInvocation(null, method, instance, arguments, false);
            GetNativeInvocations().Add(foreignFrame);
            patchState = new ObserverCameraNativePatchState(this, foreignFrame);

            if (lease != null)
            {
                currentLease = null;
                lease.Active = false;
                if (lease.FallbackTarget != null)
                    RetainFallback(lease.Token.WorldIdentity, lease.FallbackTarget);

                if (SameMethod(method, bindings.GetMethod("MoveToPos")))
                    RemoveExactOwnedTargetsIfSafe(lease);

                lease.OnRevoked?.Invoke();
            }
            else if (TryGetActiveDetachedCleanup(out CameraLease cleanupLease))
            {
                // Any unpermitted native camera boundary during detached
                // cleanup ends its local-only continuation authority. The
                // foreign native method still runs normally.
                cleanupLease.CleanupStillCurrent = false;
            }

            return true;
        }

        internal void CompleteNativeCall(
            ObserverCameraNativePatchState patchState,
            Exception exception)
        {
            if (patchState == null || patchState.Frame == null)
                return;

            NativeCameraInvocation frame =
                patchState.Frame as NativeCameraInvocation;
            if (frame == null)
                return;
            PopInvocation(frame);
            if (nativeContinuationInvalidated)
                return;
            if (!frame.IsOwned)
                return;
            CameraLease lease = frame.Lease;
            if (frame.BodyRejected || frame.RootPermit?.Rejected == true)
            {
                if (frame.IsCleanup)
                    lease.CleanupStillCurrent = false;
                else if (
                         SameMethod(frame.Method, bindings.GetMethod("AddToCameraTargets")))
                    RecordRejectedAddToPartialMutation(lease, frame);
                else if (frame.IsRoot &&
                         SameMethod(frame.Method, bindings.GetMethod("CameraFlyTo")))
                    RecordRejectedFlyToPartialMutation(lease, frame);
                return;
            }
            if (frame.IsCleanup)
            {
                if (exception != null)
                {
                    lease.CleanupStillCurrent = false;
                    return;
                }
                if (!frame.IsRoot)
                {
                    if (!MayRestoreDetachedLocalState(lease) ||
                        !CompleteOwnedCleanupChild(lease, frame))
                        lease.CleanupStillCurrent = false;
                    return;
                }

                if (!lease.CleanupStillCurrent ||
                    !MayRestoreDetachedLocalState(lease) ||
                    !lease.CleanupRestoreCompleted ||
                    !bindings.TryCaptureState(out ObserverCameraNativeState cleanupResult) ||
                    !bindings.MatchesState(lease.CleanupExpectedState, cleanupResult))
                {
                    lease.CleanupStillCurrent = false;
                }
                return;
            }
            if (!ReferenceEquals(currentLease, lease))
                return;
            if (exception != null)
            {
                Detach(lease, "native camera call threw", true);
                return;
            }
            if (!frame.IsRoot)
            {
                if (!CompleteOwnedChild(lease, frame))
                {
                    Detach(lease, "native camera child mutation exceeded its permit", true);
                    return;
                }
                if (!lease.IsTokenCurrent())
                    ScheduleLocalRestore(
                        lease,
                        lease.MayRestoreLocally,
                        "remote actor admission expired during camera call");
                return;
            }

            if (SameMethod(frame.Method, bindings.GetMethod("CameraFlyTo")) &&
                !frame.AllExpectedChildrenConsumed())
            {
                Detach(lease, "native camera root skipped a required child call", true);
                return;
            }

            if (!bindings.TryCaptureState(out ObserverCameraNativeState updated) ||
                !bindings.MatchesState(lease.ExpectedNativeState, updated))
            {
                Detach(lease, "native target or controller reference was replaced", true);
                return;
            }
            CaptureOwnedCameraTargets(
                lease,
                frame.BaselineNativeState,
                updated);
            lease.ExpectedNativeState = updated;
            if (lease.RestoreAfterRoot || !lease.IsTokenCurrent())
            {
                Release(
                    lease.Token,
                    lease.PendingRestorePredicate ?? lease.MayRestoreLocally,
                    lease.PendingRestoreReason ??
                        "remote actor admission expired during camera call");
            }
        }

        private void RecordRejectedAddToPartialMutation(
            CameraLease lease,
            NativeCameraInvocation frame)
        {
            if (lease == null || frame == null || frame.RootPermit == null ||
                !ReferenceEquals(currentLease, lease) ||
                !ReferenceEquals(frame.RootPermit.Lease, lease) ||
                !frame.RootPermit.Consumed ||
                !SameMethod(frame.RootPermit.Method, bindings.GetMethod("CameraFlyTo")) ||
                frame.BaselineNativeState == null ||
                frame.Arguments.Length != 3 ||
                !(frame.Arguments[1] is bool removeOthers) || !removeOthers ||
                !MayRestoreDetachedLocalState(lease) ||
                GetNativeInvocations().Count == 0)
            {
                return;
            }

            NativeCameraInvocation root = GetNativeInvocations()[
                GetNativeInvocations().Count - 1];
            if (!root.IsRoot || !ReferenceEquals(root.Lease, lease) ||
                !ReferenceEquals(root.RootPermit, frame.RootPermit) ||
                !SameMethod(root.Method, bindings.GetMethod("CameraFlyTo")) ||
                !root.AllExpectedChildrenConsumed())
            {
                return;
            }

            ObserverCameraNativeState before = frame.BaselineNativeState;
            if (!bindings.TryCaptureState(out ObserverCameraNativeState updated) ||
                !ReferenceEquals(updated.Controller, before.Controller) ||
                !ReferenceEquals(updated.CurrentTargetsList, before.CurrentTargetsList) ||
                updated.CurrentTargets.Length != 0 ||
                updated.CameraFlyedToTarget != before.CameraFlyedToTarget ||
                !ReferenceEquals(updated.StoredTargetsList, before.StoredTargetsList) ||
                !SameIdentitySequence(updated.StoredTargets, before.StoredTargets) ||
                !ReferenceEquals(updated.CinematicTargetsList, before.CinematicTargetsList) ||
                !SameIdentitySequence(updated.CinematicTargets, before.CinematicTargets))
            {
                return;
            }

            lease.ExpectedNativeState = updated;
            lease.PartialRootNeedsRestore = true;
        }

        private void RecordRejectedFlyToPartialMutation(
            CameraLease lease,
            NativeCameraInvocation frame)
        {
            if (lease == null || frame == null || frame.RootPermit == null ||
                !ReferenceEquals(currentLease, lease) ||
                !ReferenceEquals(frame.RootPermit.Lease, lease) ||
                !frame.RootPermit.Consumed ||
                frame.RootPermit.Rejected == false ||
                frame.BaselineNativeState == null ||
                !MayRestoreDetachedLocalState(lease) ||
                !bindings.TryCaptureState(out ObserverCameraNativeState updated) ||
                !bindings.MatchesState(lease.ExpectedNativeState, updated))
            {
                return;
            }

            ObserverCameraNativeState before = frame.BaselineNativeState;
            if (before.CameraFlyedToTarget || !updated.CameraFlyedToTarget ||
                !ReferenceEquals(updated.Controller, before.Controller) ||
                !ReferenceEquals(updated.CurrentTargetsList, before.CurrentTargetsList) ||
                !SameIdentitySequence(updated.CurrentTargets, before.CurrentTargets) ||
                ReferenceEquals(updated.StoredTargetsList, before.StoredTargetsList) ||
                !SameIdentitySequence(updated.StoredTargets, before.CurrentTargets) ||
                !ReferenceEquals(updated.CinematicTargetsList, before.CinematicTargetsList) ||
                !SameIdentitySequence(updated.CinematicTargets, before.CinematicTargets))
            {
                return;
            }

            lease.PartialRootNeedsRestore = true;
        }

        internal void Tick()
        {
            CameraLease lease = currentLease;
            if (lease == null)
                return;
            if (HasNativeInvocationForLease(lease))
            {
                if (!lease.IsTokenCurrent())
                {
                    ScheduleLocalRestore(
                        lease,
                        lease.MayRestoreLocally,
                        "remote actor admission expired");
                }
                return;
            }
            if (bindings == null ||
                !bindings.StillMatches(lease.ExpectedNativeState))
            {
                Detach(lease, "direct native camera target/list replacement", true);
                return;
            }
            if (!lease.IsTokenCurrent())
            {
                if (HasNativeInvocationForLease(lease))
                    ScheduleLocalRestore(
                        lease,
                        lease.MayRestoreLocally,
                        "remote actor admission expired");
                else
                    Release(
                        lease.Token,
                        lease.MayRestoreLocally,
                        "remote actor admission expired");
            }
        }

        /// <summary>
        /// Releases one peer's records. The peer's native lease ends only when
        /// <paramref name="releaseNative"/> is set, which the departure path does.
        /// Other peers' records and the first presentation's lease are untouched.
        /// </summary>
        internal void ReleaseSteamPeerRecords(ulong steamId, bool releaseNative, string reason)
        {
            ReleasePeerRecords(
                token => token.SenderSteamId == steamId,
                releaseNative,
                reason);
        }

        /// <summary>
        /// Releases every peer's record at a session boundary. The native lease is
        /// not touched here; it ends through its own presentation's termination.
        /// </summary>
        internal void ReleaseAllPeerRecords(string reason)
        {
            ReleasePeerRecords(token => true, false, reason);
        }

        /// <summary>
        /// Releases the records whose actor admission is no longer current. The
        /// caller's predicate receives each token's actor admission object.
        /// </summary>
        internal void ReleaseStalePeerRecords(
            Func<object, bool> isCurrentAdmission,
            bool releaseNative,
            string reason)
        {
            if (isCurrentAdmission == null)
                throw new ArgumentNullException(nameof(isCurrentAdmission));

            ReleasePeerRecords(
                token => !isCurrentAdmission(token.ActorAdmission),
                releaseNative,
                reason);
        }

        private void ReleasePeerRecords(
            Func<ObserverCameraPresentationToken, bool> matches,
            bool releaseNative,
            string reason)
        {
            foreach (ulong steamId in new List<ulong>(peerRecords.Keys))
            {
                ObserverCameraPresentationToken record;
                if (!peerRecords.TryGetValue(steamId, out record) ||
                    !matches(record))
                {
                    continue;
                }
                peerRecords.Remove(steamId);
            }

            CameraLease lease = currentLease;
            if (releaseNative && lease != null && matches(lease.Token))
                Release(lease.Token, lease.MayRestoreLocally, reason);
        }

        internal void ForceTeardown(
            Func<bool> mayRestore,
            string reason)
        {
            CameraLease lease = currentLease;
            if (lease == null)
                return;
            Release(lease.Token, mayRestore, reason);
        }

        internal static bool IsOwnedCameraRestoreBroadcastSuppressed(
            MethodBase originalMethod)
        {
            List<OwnedCameraBroadcastSuppression> suppressions =
                GetOwnedCameraBroadcastSuppressions();
            if (suppressions.Count == 0)
                return false;

            OwnedCameraBroadcastSuppression current =
                suppressions[suppressions.Count - 1];
            return SameMethod(originalMethod, current.TargetMethod) &&
                   SameMethod(
                       GetDirectCameraBroadcastCaller(current.TargetMethod),
                       current.Callsite);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void InvokeOwnedCameraFlyBack(CameraLease lease)
        {
            MethodInfo target = bindings?.GetMethod("CameraFlyBack");
            MethodBase callsite = MethodBase.GetCurrentMethod();
            if (target == null || callsite == null || lease == null ||
                !lease.DetachedCleanupAuthorized)
                return;

            List<OwnedCameraBroadcastSuppression> suppressions =
                GetOwnedCameraBroadcastSuppressions();
            var scope = new OwnedCameraBroadcastSuppression(target, callsite);
            var permit = new RootCameraPermit(
                lease,
                target,
                true,
                callsite,
                null,
                new object[] { null, 0.7f });
            List<RootCameraPermit> permits = GetRootPermits();
            suppressions.Add(scope);
            permits.Add(permit);
            try
            {
                CameraTools.CameraFlyBack();
            }
            finally
            {
                if (permits.Count > 0 && ReferenceEquals(permits[permits.Count - 1], permit))
                    permits.RemoveAt(permits.Count - 1);
                else
                    permits.Clear();
                if (suppressions.Count > 0 &&
                    ReferenceEquals(suppressions[suppressions.Count - 1], scope))
                {
                    suppressions.RemoveAt(suppressions.Count - 1);
                }
                else
                {
                    suppressions.Clear();
                }
            }
        }

        private static MethodBase GetDirectCameraBroadcastCaller(
            MethodBase nativeTarget)
        {
            StackFrame[] frames = new StackTrace(1, false).GetFrames();
            if (frames == null)
                return null;

            MethodBase suppressionMethod = typeof(ObserverCameraLeaseOwner).GetMethod(
                nameof(IsOwnedCameraRestoreBroadcastSuppressed),
                BindingFlags.Static | BindingFlags.NonPublic);
            MethodBase callerDiscoveryMethod = typeof(ObserverCameraLeaseOwner).GetMethod(
                nameof(GetDirectCameraBroadcastCaller),
                BindingFlags.Static | BindingFlags.NonPublic);
            for (int i = 0; i < frames.Length; i++)
            {
                MethodBase method =
                    ObserverCameraNativePatches.ResolveManagedCallerFromStackframe(
                        frames[i]);
                Type declaring = method?.DeclaringType;
                if (method == null ||
                    SameMethod(method, nativeTarget) ||
                    SameMethod(method, suppressionMethod) ||
                    SameMethod(method, callerDiscoveryMethod) ||
                    declaring == typeof(ObserverCameraNativePatches) ||
                    declaring ==
                        typeof(GraveyardKeeperCoop.Patches.CutsceneCameraBroadcastPatches))
                {
                    continue;
                }
                return method;
            }
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private bool InvokeOwnedFlyTo(
            CameraLease lease,
            Transform target,
            float duration)
        {
            MethodBase callsite = MethodBase.GetCurrentMethod();
            MethodInfo nativeTarget = bindings?.GetMethod("CameraFlyTo");
            if (nativeTarget == null || callsite == null)
            {
                Detach(lease, "camera fly-to callsite was unavailable", true);
                return false;
            }
            var permit = new RootCameraPermit(
                lease,
                nativeTarget,
                false,
                callsite,
                null,
                new object[] { target, null, duration });
            List<RootCameraPermit> permits = GetRootPermits();
            permits.Add(permit);
            try
            {
                CameraTools.CameraFlyTo(target, null, duration);
                return permit.Consumed && !permit.Rejected;
            }
            finally
            {
                if (permits.Count > 0 && ReferenceEquals(permits[permits.Count - 1], permit))
                    permits.RemoveAt(permits.Count - 1);
                else
                {
                    permits.Clear();
                    Detach(lease, "camera call permit stack was corrupted", true);
                }
            }
        }

        private bool IsLeaseStillApplicable(CameraLease lease)
        {
            return lease != null &&
                   ReferenceEquals(currentLease, lease) &&
                   lease.IsTokenCurrent() &&
                   bindings != null &&
                   bindings.StillMatches(lease.ExpectedNativeState);
        }

        private static void ScheduleLocalRestore(
            CameraLease lease,
            Func<bool> predicate,
            string reason)
        {
            lease.RestoreAfterRoot = true;
            lease.PendingRestorePredicate = predicate;
            lease.PendingRestoreReason = reason;
        }

        private static bool HasNativeInvocationForLease(CameraLease lease)
        {
            List<NativeCameraInvocation> frames = GetNativeInvocations();
            for (int i = 0; i < frames.Count; i++)
            {
                if (ReferenceEquals(frames[i].Lease, lease))
                    return true;
            }
            return false;
        }

        private static bool HasAnyNativeInvocation() =>
            GetNativeInvocations().Count > 0;

        private static bool HasOwnedRootNativeInvocation()
        {
            List<NativeCameraInvocation> frames = GetNativeInvocations();
            for (int i = 0; i < frames.Count; i++)
            {
                if (frames[i].IsOwned && frames[i].IsRoot)
                    return true;
            }
            return false;
        }

        private bool IsObsoleteOwnedChildContinuation(
            MethodBase method,
            object instance,
            object[] arguments)
        {
            List<NativeCameraInvocation> frames = GetNativeInvocations();
            if (frames.Count == 0)
                return false;

            NativeCameraInvocation parent = frames[frames.Count - 1];
            if (!parent.IsOwned || parent.Lease == null)
            {
                return false;
            }

            for (int i = 0; i < parent.Children.Count; i++)
            {
                ExpectedNativeChild child = parent.Children[i];
                if (!child.Consumed && SameMethod(child.Method, method) &&
                    SameMethod(GetDirectManagedCaller(method), parent.Method))
                {
                    if (!child.MatchesArguments(arguments) ||
                        !MatchesChildInstance(parent.Lease, method, instance))
                    {
                        if (parent.RootPermit != null)
                            parent.RootPermit.Rejected = true;
                        parent.BodyRejected = true;
                        return true;
                    }
                    bool attached = ReferenceEquals(currentLease, parent.Lease) &&
                        MayRestoreDetachedLocalState(parent.Lease);
                    bool detachedCleanup = parent.IsCleanup && currentLease == null &&
                        parent.Lease.DetachedCleanupAuthorized &&
                        parent.Lease.CleanupStillCurrent &&
                        MayRestoreDetachedLocalState(parent.Lease);
                    // An exact continuation from this parent with a changed
                    // controller or expired local lifetime is obsolete, not
                    // an independent native request. Do not let it append an
                    // old target into a replacement controller.
                    return nativeContinuationInvalidated ||
                           !MatchesChildInstance(parent.Lease, method, instance) ||
                           (!attached && !detachedCleanup);
                }
            }
            return false;
        }

        private bool IsObsoleteOwnedRootCall(
            MethodBase method,
            object instance,
            object[] arguments)
        {
            List<RootCameraPermit> permits = GetRootPermits();
            if (permits.Count == 0)
                return false;

            RootCameraPermit root = permits[permits.Count - 1];
            if (root.Consumed || !SameMethod(root.Method, method) ||
                !ReferenceEquals(instance, root.Instance) ||
                !SameMethod(
                    GetDirectManagedCaller(method, root.Callsite),
                    root.Callsite))
            {
                return false;
            }

            // The exact callsite identifies the pending native invocation even
            // when an earlier Harmony prefix has mutated its by-ref arguments.
            // Argument equality is permission validation, not invocation
            // attribution: a changed owned root must be suppressed, never
            // reclassified as unrelated native work.
            if (nativeContinuationInvalidated || !root.MatchesArguments(arguments))
            {
                root.Rejected = true;
                return true;
            }

            bool attached = ReferenceEquals(currentLease, root.Lease) &&
                MayRestoreDetachedLocalState(root.Lease);
            bool detachedCleanup = root.IsCleanup &&
                currentLease == null &&
                root.Lease.DetachedCleanupAuthorized &&
                root.Lease.CleanupStillCurrent &&
                MayRestoreDetachedLocalState(root.Lease);
            if (!attached && !detachedCleanup)
            {
                root.Rejected = true;
                return true;
            }
            return false;
        }

        private bool TryConsumeOwnedNativeCall(
            CameraLease lease,
            MethodBase method,
            object instance,
            object[] arguments,
            out ObserverCameraNativePatchState patchState)
        {
            patchState = null;
            List<RootCameraPermit> permits = GetRootPermits();
            if (permits.Count > 0)
            {
                RootCameraPermit root = permits[permits.Count - 1];
                if (ReferenceEquals(root.Lease, lease) &&
                    !root.Consumed && SameMethod(root.Method, method) &&
                    ReferenceEquals(instance, root.Instance) &&
                    root.MatchesArguments(arguments) &&
                    SameMethod(
                        GetDirectManagedCaller(method, root.Callsite),
                        root.Callsite))
                {
                    bool attached = ReferenceEquals(currentLease, lease) &&
                        MayRestoreDetachedLocalState(lease);
                    bool detachedCleanup = root.IsCleanup &&
                        currentLease == null &&
                        lease.DetachedCleanupAuthorized &&
                        lease.CleanupStillCurrent &&
                        MayRestoreDetachedLocalState(lease) &&
                        bindings.TryCaptureState(out ObserverCameraNativeState current) &&
                        bindings.MatchesState(lease.CleanupExpectedState, current);
                    if (!attached && !detachedCleanup)
                        return false;

                    root.Consumed = true;
                    NativeCameraInvocation frame =
                        CreateInvocation(
                            lease,
                            method,
                            instance,
                            arguments,
                            true,
                            root.IsCleanup,
                            root);
                    GetNativeInvocations().Add(frame);
                    patchState = new ObserverCameraNativePatchState(this, frame);
                    return true;
                }
            }

            List<NativeCameraInvocation> frames = GetNativeInvocations();
            if (frames.Count == 0)
                return false;

            NativeCameraInvocation parent = frames[frames.Count - 1];
            bool attachedParent = ReferenceEquals(currentLease, lease) &&
                MayRestoreDetachedLocalState(lease);
            bool detachedCleanupParent = parent.IsCleanup &&
                currentLease == null &&
                lease.DetachedCleanupAuthorized &&
                lease.CleanupStillCurrent &&
                MayRestoreDetachedLocalState(lease);
            if (!parent.IsOwned || !ReferenceEquals(parent.Lease, lease) ||
                (!attachedParent && !detachedCleanupParent))
            {
                return false;
            }
            for (int i = 0; i < parent.Children.Count; i++)
            {
                ExpectedNativeChild child = parent.Children[i];
                if (child.Consumed || !SameMethod(child.Method, method) ||
                    !child.MatchesArguments(arguments) ||
                    !MatchesChildInstance(lease, method, instance) ||
                    !SameMethod(GetDirectManagedCaller(method), parent.Method))
                {
                    continue;
                }

                child.Consumed = true;
                NativeCameraInvocation frame =
                    CreateInvocation(
                        lease,
                        method,
                        instance,
                        arguments,
                        false,
                        parent.IsCleanup,
                        parent.RootPermit);
                frames.Add(frame);
                patchState = new ObserverCameraNativePatchState(this, frame);
                return true;
            }

            return false;
        }

        private bool TryConsumeDetachedCleanupCall(
            MethodBase method,
            object instance,
            object[] arguments,
            out ObserverCameraNativePatchState patchState)
        {
            patchState = null;
            if (currentLease != null)
                return false;

            CameraLease candidate = null;
            List<RootCameraPermit> permits = GetRootPermits();
            if (permits.Count > 0 && permits[permits.Count - 1].IsCleanup)
                candidate = permits[permits.Count - 1].Lease;

            List<NativeCameraInvocation> frames = GetNativeInvocations();
            if (candidate == null && frames.Count > 0 &&
                frames[frames.Count - 1].IsCleanup)
            {
                candidate = frames[frames.Count - 1].Lease;
            }

            return candidate != null &&
                   candidate.DetachedCleanupAuthorized &&
                   candidate.CleanupStillCurrent &&
                   MayRestoreDetachedLocalState(candidate) &&
                   TryConsumeOwnedNativeCall(
                       candidate,
                       method,
                       instance,
                       arguments,
                       out patchState);
        }

        private static bool TryGetActiveDetachedCleanup(out CameraLease lease)
        {
            List<NativeCameraInvocation> frames = GetNativeInvocations();
            for (int i = frames.Count - 1; i >= 0; i--)
            {
                if (frames[i].IsCleanup && frames[i].Lease != null)
                {
                    lease = frames[i].Lease;
                    return true;
                }
            }
            lease = null;
            return false;
        }

        private bool MatchesChildInstance(
            CameraLease lease,
            MethodBase method,
            object instance)
        {
            return (!SameMethod(method, bindings.GetMethod("ControllerAddCameraTarget")) &&
                    !SameMethod(method, bindings.GetMethod("ControllerMoveCameraInstantly")) &&
                    !SameMethod(method, bindings.GetMethod("ControllerResetMovement"))) ||
                   (lease != null &&
                    ReferenceEquals(instance, lease.Token.CameraController));
        }

        private bool CompleteOwnedChild(
            CameraLease lease,
            NativeCameraInvocation frame)
        {
            if (!bindings.TryCaptureState(out ObserverCameraNativeState updated))
                return false;

            if (SameMethod(frame.Method, bindings.GetMethod("StoreCameraTargets")))
            {
                ObserverCameraNativeState before = frame.BaselineNativeState;
                return before != null &&
                       !before.CameraFlyedToTarget &&
                       updated.CameraFlyedToTarget &&
                       ReferenceEquals(updated.Controller, before.Controller) &&
                       ReferenceEquals(updated.CurrentTargetsList, before.CurrentTargetsList) &&
                       SameIdentitySequence(updated.CurrentTargets, before.CurrentTargets) &&
                       !ReferenceEquals(updated.StoredTargetsList, before.StoredTargetsList) &&
                       SameIdentitySequence(updated.StoredTargets, before.CurrentTargets) &&
                       ReferenceEquals(updated.CinematicTargetsList, before.CinematicTargetsList) &&
                       SameIdentitySequence(updated.CinematicTargets, before.CinematicTargets) &&
                       SetExpectedNativeState(lease, updated);
            }

            if (SameMethod(frame.Method, bindings.GetMethod("AddToCameraTargets")))
            {
                ObserverCameraNativeState before = frame.BaselineNativeState;
                Transform expectedTarget = frame.ExpectedTarget;
                if (before == null || expectedTarget == null ||
                    !ReferenceEquals(updated.Controller, before.Controller) ||
                    !ReferenceEquals(updated.CurrentTargetsList, before.CurrentTargetsList) ||
                    updated.CurrentTargets.Length != 2 ||
                    !(updated.CurrentTargets[1] is Transform actualTarget) ||
                    !ReferenceEquals(actualTarget, expectedTarget) ||
                    ContainsCameraTarget(before.CurrentTargets, updated.CurrentTargets[0]) ||
                    !ReferenceEquals(updated.StoredTargetsList, before.StoredTargetsList) ||
                    !SameIdentitySequence(updated.StoredTargets, before.StoredTargets) ||
                    !ReferenceEquals(updated.CinematicTargetsList, before.CinematicTargetsList) ||
                    !SameIdentitySequence(updated.CinematicTargets, before.CinematicTargets) ||
                    updated.CameraFlyedToTarget != before.CameraFlyedToTarget)
                {
                    return false;
                }
                return SetExpectedNativeState(lease, updated);
            }

            if (SameMethod(frame.Method, bindings.GetMethod("MoveToPos")))
            {
                // AddToCameraTargets removes old active targets before this
                // exact zero-duration child. The enclosing Add finalizer
                // validates the completed target list.
                return true;
            }

            if (SameMethod(frame.Method, bindings.GetMethod("ControllerAddCameraTarget")))
            {
                // The enclosing CameraTools.AddToCameraTargets finalizer
                // validates the completed active-target list. This exact
                // controller call is only a scoped child permit here.
                return true;
            }

            if (SameMethod(frame.Method, bindings.GetMethod("ControllerMoveCameraInstantly")) ||
                SameMethod(frame.Method, bindings.GetMethod("ControllerResetMovement")))
            {
                // ResetMovement follows MoveCameraInstantlyToPosition's
                // transform write. That setter may synchronously re-enter
                // gameplay, so the reset is admitted only as the exact child
                // of the still-current, pinned controller invocation.
                return true;
            }

            return false;
        }

        private bool CompleteOwnedCleanupChild(
            CameraLease lease,
            NativeCameraInvocation frame)
        {
            if (lease == null || !lease.CleanupStillCurrent ||
                !MayRestoreDetachedLocalState(lease) ||
                frame == null || !frame.IsCleanup)
            {
                return false;
            }

            if (SameMethod(frame.Method, bindings.GetMethod("RestoreCameraTargets")))
            {
                if (!bindings.TryCaptureState(out ObserverCameraNativeState restored) ||
                    !IsExpectedDetachedRestoreResult(frame.BaselineNativeState, restored, lease))
                {
                    return false;
                }

                lease.CleanupRestoreCompleted = true;
                lease.CleanupExpectedState = restored;
                return true;
            }

            if (!CompleteOwnedChild(lease, frame) ||
                !bindings.TryCaptureState(out ObserverCameraNativeState updated))
            {
                return false;
            }

            lease.CleanupExpectedState = updated;
            return true;
        }

        private bool CanContinueDetachedRestore(
            NativeCameraInvocation frame,
            out ObserverCameraNativeState current)
        {
            current = null;
            if (frame == null || !SameMethod(frame.Method, bindings.GetMethod("RestoreCameraTargets")) ||
                !frame.IsCleanup || frame.BaselineNativeState == null ||
                !MayRestoreDetachedLocalState(frame.Lease) ||
                !bindings.TryCaptureState(out current))
            {
                return false;
            }

            ObserverCameraNativeState before = frame.BaselineNativeState;
            if (current.CameraFlyedToTarget ||
                !ReferenceEquals(current.Controller, before.Controller) ||
                !ReferenceEquals(current.StoredTargetsList, before.StoredTargetsList) ||
                !SameIdentitySequence(current.StoredTargets, before.StoredTargets) ||
                !ReferenceEquals(current.CinematicTargetsList, before.CinematicTargetsList) ||
                !SameIdentitySequence(current.CinematicTargets, before.CinematicTargets))
            {
                return false;
            }

            // The non-empty saved-list branch assigns that exact retained list
            // before reaching the shared clear-field tail. The empty branch
            // reaches the same point only after its exact local-player Add
            // child has completed and recorded its bounded state.
            bool restoredSavedList = before.StoredTargets.Length > 0 &&
                ReferenceEquals(current.CurrentTargetsList, before.StoredTargetsList) &&
                SameIdentitySequence(current.CurrentTargets, before.StoredTargets);
            bool restoredFallback = before.StoredTargets.Length == 0 &&
                frame.Lease.CleanupExpectedState != null &&
                bindings.MatchesState(frame.Lease.CleanupExpectedState, current);
            return restoredSavedList || restoredFallback;
        }

        private static bool MayRestoreDetachedLocalState(CameraLease lease)
        {
            if (lease?.MayRestoreLocally == null)
                return false;
            try
            {
                return lease.MayRestoreLocally();
            }
            catch
            {
                return false;
            }
        }

        private bool IsExpectedDetachedRestoreResult(
            ObserverCameraNativeState before,
            ObserverCameraNativeState restored,
            CameraLease lease)
        {
            if (before == null || restored == null || lease == null ||
                restored.CameraFlyedToTarget ||
                !ReferenceEquals(restored.Controller, before.Controller) ||
                !ReferenceEquals(restored.CinematicTargetsList, before.CinematicTargetsList) ||
                !SameIdentitySequence(restored.CinematicTargets, before.CinematicTargets) ||
                ReferenceEquals(restored.StoredTargetsList, before.StoredTargetsList) ||
                restored.StoredTargets.Length != 0)
            {
                return false;
            }

            if (before.StoredTargets.Length > 0)
            {
                return ReferenceEquals(restored.CurrentTargetsList, before.StoredTargetsList) &&
                       SameIdentitySequence(restored.CurrentTargets, before.StoredTargets);
            }

            if (!TryResolveLocalCameraTarget(lease.Token.LocalAvatar, out Transform localTarget))
                return false;
            return ReferenceEquals(restored.CurrentTargetsList, before.CurrentTargetsList) &&
                   restored.CurrentTargets.Length == 2 &&
                   ReferenceEquals(restored.CurrentTargets[1], localTarget);
        }

        private static bool TryResolveLocalCameraTarget(object localAvatar, out Transform target)
        {
            target = localAvatar as Transform;
            if (target != null)
                return true;
            if (localAvatar is GameObject gameObject)
            {
                target = gameObject.transform;
                return target != null;
            }
            if (localAvatar is Component component)
            {
                target = component.transform;
                return target != null;
            }
            return false;
        }

        private static bool SetExpectedNativeState(
            CameraLease lease,
            ObserverCameraNativeState updated)
        {
            lease.ExpectedNativeState = updated;
            return true;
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

        private NativeCameraInvocation CreateInvocation(
            CameraLease lease,
            MethodBase method,
            object instance,
            object[] arguments,
            bool isRoot,
            bool isCleanup = false,
            RootCameraPermit rootPermit = null)
        {
            ObserverCameraNativeState baseline = lease?.ExpectedNativeState;
            if (isCleanup && bindings != null &&
                bindings.TryCaptureState(out ObserverCameraNativeState current))
            {
                baseline = current;
            }
            var frame = new NativeCameraInvocation(
                lease,
                method,
                instance,
                arguments,
                isRoot,
                baseline,
                isCleanup,
                rootPermit);
            if (lease == null)
                return frame;

            if (isCleanup && SameMethod(method, bindings.GetMethod("CameraFlyBack")))
            {
                float duration = arguments != null && arguments.Length > 1 &&
                                 arguments[1] is float value
                    ? value
                    : float.NaN;
                frame.Children.Add(new ExpectedNativeChild(
                    bindings.GetMethod("RestoreCameraTargets"),
                    duration));
            }
            else if (isCleanup && SameMethod(method, bindings.GetMethod("RestoreCameraTargets")))
            {
                if (baseline != null && baseline.StoredTargets.Length == 0 &&
                    TryResolveLocalCameraTarget(lease.Token.LocalAvatar, out Transform localTarget))
                {
                    float duration = arguments != null && arguments.Length > 0 &&
                                     arguments[0] is float value
                        ? value
                        : float.NaN;
                    frame.Children.Add(new ExpectedNativeChild(
                        bindings.GetMethod("AddToCameraTargets"),
                        localTarget,
                        true,
                        duration));
                }
            }
            else if (SameMethod(method, bindings.GetMethod("CameraFlyTo")))
            {
                if (!ReadCameraFlyedToTarget())
                    frame.Children.Add(new ExpectedNativeChild(
                        bindings.GetMethod("StoreCameraTargets")));

                object target = arguments != null && arguments.Length > 0
                    ? arguments[0]
                    : null;
                object duration = arguments != null && arguments.Length > 2
                    ? arguments[2]
                    : null;
                frame.Children.Add(new ExpectedNativeChild(
                    bindings.GetMethod("AddToCameraTargets"),
                    target,
                    true,
                    duration));
            }
            else if (SameMethod(method, bindings.GetMethod("AddToCameraTargets")))
            {
                frame.ExpectedTarget = arguments != null && arguments.Length > 0
                    ? arguments[0] as Transform
                    : null;
                float duration = arguments != null && arguments.Length > 2 &&
                                 arguments[2] is float value
                    ? value
                    : float.NaN;
                object target = arguments != null && arguments.Length > 0
                    ? arguments[0]
                    : null;
                // Native code widens Mathf.Abs(float) to double before
                // comparing against the double literal 0.01. Since 0.01f is
                // slightly below 0.01d, preserve the exact boundary behavior.
                if (Math.Abs((double)duration) < 0.01d &&
                    target is Transform transform)
                {
                    Vector3 position = transform.position;
                    frame.Children.Add(new ExpectedNativeChild(
                        bindings.GetMethod("MoveToPos"),
                        new Vector2(position.x, position.y)));
                }
                frame.Children.Add(new ExpectedNativeChild(
                    bindings.GetMethod("ControllerAddCameraTarget"),
                    frame.ExpectedTarget,
                    10000f,
                    10000f,
                    duration,
                    new Vector2(0f, 0f)));
            }
            else if (SameMethod(method, bindings.GetMethod("MoveToPos")))
            {
                if (arguments != null && arguments.Length == 1 &&
                    arguments[0] is Vector2 position)
                {
                    frame.Children.Add(new ExpectedNativeChild(
                        bindings.GetMethod("ControllerMoveCameraInstantly"),
                        position));
                }
            }
            else if (SameMethod(method, bindings.GetMethod("ControllerMoveCameraInstantly")))
            {
                frame.Children.Add(new ExpectedNativeChild(
                    bindings.GetMethod("ControllerResetMovement")));
            }

            return frame;
        }

        private bool ReadCameraFlyedToTarget()
        {
            try
            {
                return (bool)bindings.CameraFlyedToTargetField.GetValue(null);
            }
            catch
            {
                return true;
            }
        }

        private static MethodBase GetDirectManagedCaller(
            MethodBase nativeTarget,
            MethodBase expectedCallsite = null)
        {
            StackFrame[] frames = new StackTrace(1, false).GetFrames();
            if (frames == null)
                return null;
            for (int i = 0; i < frames.Length; i++)
            {
                MethodBase method =
                    ObserverCameraNativePatches.ResolveManagedCallerFromStackframe(
                        frames[i]);
                Type declaring = method?.DeclaringType;
                if (method != null && SameMethod(method, expectedCallsite))
                    return method;
                if (method == null || SameMethod(method, nativeTarget) ||
                    declaring == typeof(ObserverCameraNativePatches) ||
                    declaring == typeof(ObserverCameraLeaseOwner))
                {
                    continue;
                }
                return method;
            }
            return null;
        }

        private void PopInvocation(NativeCameraInvocation frame)
        {
            List<NativeCameraInvocation> frames = GetNativeInvocations();
            if (frames.Count > 0 && ReferenceEquals(frames[frames.Count - 1], frame))
            {
                frames.RemoveAt(frames.Count - 1);
                return;
            }

            frames.Clear();
            if (ReferenceEquals(currentLease, frame.Lease))
                Detach(frame.Lease, "native camera callback stack was corrupted", true);
        }

        private void Detach(CameraLease lease, string reason, bool notifyOwner)
        {
            if (lease == null || !ReferenceEquals(currentLease, lease))
                return;
            currentLease = null;
            lease.Active = false;
            if (lease.FallbackTarget != null)
                RetainFallback(lease.Token.WorldIdentity, lease.FallbackTarget);
            if (notifyOwner)
                lease.OnRevoked?.Invoke();
        }

        private void CaptureOwnedCameraTargets(
            CameraLease lease,
            ObserverCameraNativeState beforeState,
            ObserverCameraNativeState updated)
        {
            object[] before = beforeState?.CurrentTargets;
            object[] after = updated.CurrentTargets;
            for (int i = 0; i + 1 < after.Length; i += 2)
            {
                object cameraTarget = after[i];
                if (!ContainsCameraTarget(before, cameraTarget) &&
                    ReferenceEquals(after[i + 1], lease.ActiveTarget) &&
                    !ContainsOwnedCameraTarget(lease.OwnedCameraTargets, cameraTarget))
                {
                    lease.OwnedCameraTargets.Add(new OwnedCameraTarget(
                        cameraTarget,
                        (Transform)after[i + 1]));
                }
            }
        }

        private void RemoveExactOwnedTargetsIfSafe(CameraLease lease)
        {
            if (bindings == null || lease.ExpectedNativeState == null ||
                !bindings.TryCaptureState(out ObserverCameraNativeState current) ||
                !bindings.MatchesState(lease.ExpectedNativeState, current))
            {
                return;
            }

            for (int i = 0; i + 1 < current.StoredTargets.Length; i += 2)
            {
                if (ContainsOwnedCameraTarget(
                        lease.OwnedCameraTargets,
                        current.StoredTargets[i]))
                {
                    return;
                }
            }

            for (int i = 0; i < current.CinematicTargets.Length; i++)
            {
                if (ContainsOwnedCameraTransform(
                        lease.OwnedCameraTargets,
                        current.CinematicTargets[i]))
                {
                    return;
                }
            }

            if (!(current.CurrentTargetsList is IList targets))
                return;
            for (int i = targets.Count - 1; i >= 0; i--)
            {
                object candidate = targets[i];
                if (ContainsOwnedCameraTarget(lease.OwnedCameraTargets, candidate))
                    targets.RemoveAt(i);
            }
        }

        private void RetainFallback(object worldIdentity, GameObject fallback)
        {
            if (fallback == null)
                return;
            for (int i = 0; i < retainedFallbacks.Count; i++)
            {
                if (ReferenceEquals(retainedFallbacks[i].Fallback, fallback))
                    return;
            }
            retainedFallbacks.Add(new RetainedFallback(worldIdentity, fallback));
        }

        private void PruneDestroyedFallbacks()
        {
            for (int i = retainedFallbacks.Count - 1; i >= 0; i--)
            {
                if (retainedFallbacks[i].Fallback == null)
                    retainedFallbacks.RemoveAt(i);
            }
        }

        private GameObject CreateFallbackTarget(object worldIdentity)
        {
            var fallback = new GameObject("Remote Cutscene Camera Target");
            // Reserve immediately after allocation, before any Unity property
            // setter can throw or invoke user callbacks. This bounds repeated
            // failures without destroying an object that may have escaped.
            RetainFallback(worldIdentity, fallback);
            fallback.hideFlags = HideFlags.HideInHierarchy;
            return fallback;
        }

        private static Transform ResolveWorldRootTransform(object worldRoot)
        {
            Transform parent = worldRoot as Transform;
            if (parent == null && worldRoot is GameObject gameObject)
                parent = gameObject.transform;
            if (parent == null && worldRoot is Component component)
                parent = component.transform;
            return parent;
        }

        private static bool ContainsCameraTarget(object[] values, object target)
        {
            for (int i = 0; values != null && i + 1 < values.Length; i += 2)
            {
                if (ReferenceEquals(values[i], target))
                    return true;
            }
            return false;
        }

        private static bool ContainsIdentity(IList<object> values, object target)
        {
            for (int i = 0; i < values.Count; i++)
            {
                if (ReferenceEquals(values[i], target))
                    return true;
            }
            return false;
        }

        private static bool ContainsOwnedCameraTarget(
            IList<OwnedCameraTarget> values,
            object candidate)
        {
            for (int i = 0; i < values.Count; i++)
            {
                if (ReferenceEquals(values[i].CameraTarget, candidate))
                    return true;
            }
            return false;
        }

        private static bool ContainsOwnedCameraTransform(
            IList<OwnedCameraTarget> values,
            object candidate)
        {
            for (int i = 0; i < values.Count; i++)
            {
                if (ReferenceEquals(values[i].TargetTransform, candidate))
                    return true;
            }
            return false;
        }

        private static bool IsFinite(Vector3 value) =>
            IsFinite(value.x) && IsFinite(value.y) && IsFinite(value.z);

        private static bool IsSafeCameraPosition(Vector3 value)
        {
            const float maximumCoordinate = 1000000f;
            return IsFinite(value) &&
                   Math.Abs((double)value.x) <= maximumCoordinate &&
                   Math.Abs((double)value.y) <= maximumCoordinate &&
                   Math.Abs((double)value.z) <= maximumCoordinate;
        }

        private static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);

        private static List<RootCameraPermit> GetRootPermits() =>
            rootPermits ?? (rootPermits = new List<RootCameraPermit>());

        private static List<NativeCameraInvocation> GetNativeInvocations() =>
            nativeInvocations ?? (nativeInvocations = new List<NativeCameraInvocation>());

        private static List<OwnedCameraBroadcastSuppression>
            GetOwnedCameraBroadcastSuppressions() =>
            ownedCameraBroadcastSuppressions ??
            (ownedCameraBroadcastSuppressions =
                new List<OwnedCameraBroadcastSuppression>());

        private sealed class OwnedCameraBroadcastSuppression
        {
            internal OwnedCameraBroadcastSuppression(
                MethodBase targetMethod,
                MethodBase callsite)
            {
                TargetMethod = targetMethod;
                Callsite = callsite;
            }

            internal readonly MethodBase TargetMethod;
            internal readonly MethodBase Callsite;
        }

        private sealed class CameraLease
        {
            internal CameraLease(
                ObserverCameraPresentationToken token,
                Func<bool> isTokenCurrent,
                Func<bool> mayRestoreLocally,
                Action onRevoked,
                ObserverCameraNativeState initialState)
            {
                Token = token;
                IsTokenCurrent = isTokenCurrent;
                MayRestoreLocally = mayRestoreLocally;
                OnRevoked = onRevoked;
                ExpectedNativeState = initialState;
            }

            internal readonly ObserverCameraPresentationToken Token;
            internal readonly Func<bool> IsTokenCurrent;
            internal readonly Func<bool> MayRestoreLocally;
            internal readonly Action OnRevoked;
            internal readonly List<OwnedCameraTarget> OwnedCameraTargets =
                new List<OwnedCameraTarget>();
            internal ObserverCameraNativeState ExpectedNativeState;
            internal ObserverCameraNativeState CleanupExpectedState;
            internal Transform ActiveTarget;
            internal GameObject FallbackTarget;
            internal bool Active = true;
            internal bool DetachedCleanupAuthorized;
            internal bool CleanupStillCurrent;
            internal bool CleanupRestoreCompleted;
            internal bool PartialRootNeedsRestore;
            internal bool RestoreAfterRoot;
            internal Func<bool> PendingRestorePredicate;
            internal string PendingRestoreReason;
        }

        private sealed class OwnedCameraTarget
        {
            internal OwnedCameraTarget(object cameraTarget, Transform targetTransform)
            {
                CameraTarget = cameraTarget;
                TargetTransform = targetTransform;
            }

            internal readonly object CameraTarget;
            internal readonly Transform TargetTransform;
        }

        private sealed class RetainedFallback
        {
            internal RetainedFallback(object worldIdentity, GameObject fallback)
            {
                WorldIdentity = worldIdentity;
                Fallback = fallback;
            }

            internal readonly object WorldIdentity;
            internal readonly GameObject Fallback;
        }

        private sealed class RootCameraPermit
        {
            internal RootCameraPermit(
                CameraLease lease,
                MethodInfo method,
                bool isCleanup,
                MethodBase callsite,
                object instance,
                object[] arguments)
            {
                Lease = lease;
                Method = method;
                IsCleanup = isCleanup;
                Callsite = callsite;
                Instance = instance;
                Arguments = arguments ?? Array.Empty<object>();
            }

            internal readonly CameraLease Lease;
            internal readonly MethodInfo Method;
            internal readonly bool IsCleanup;
            internal readonly MethodBase Callsite;
            internal readonly object Instance;
            internal readonly object[] Arguments;
            internal bool Consumed;
            internal bool Rejected;

            internal bool MatchesArguments(object[] actual) =>
                MatchesNativeArguments(Arguments, actual);
        }

        private sealed class NativeCameraInvocation
        {
            internal NativeCameraInvocation(
                CameraLease lease,
                MethodBase method,
                object instance,
                object[] arguments,
                bool isRoot,
                ObserverCameraNativeState baselineNativeState,
                bool isCleanup,
                RootCameraPermit rootPermit)
            {
                Lease = lease;
                Method = method;
                Instance = instance;
                Arguments = arguments == null
                    ? Array.Empty<object>()
                    : (object[])arguments.Clone();
                IsRoot = isRoot;
                IsOwned = lease != null;
                BaselineNativeState = baselineNativeState;
                IsCleanup = isCleanup;
                RootPermit = rootPermit;
            }

            internal readonly CameraLease Lease;
            internal readonly MethodBase Method;
            internal readonly object Instance;
            internal readonly object[] Arguments;
            internal readonly bool IsRoot;
            internal readonly bool IsOwned;
            internal readonly bool IsCleanup;
            internal readonly RootCameraPermit RootPermit;
            internal readonly ObserverCameraNativeState BaselineNativeState;
            internal readonly List<ExpectedNativeChild> Children =
                new List<ExpectedNativeChild>();
            internal Transform ExpectedTarget;
            internal bool BodyRejected;

            internal bool MatchesArguments(object[] actual) =>
                MatchesNativeArguments(Arguments, actual);

            internal bool AllExpectedChildrenConsumed()
            {
                for (int i = 0; i < Children.Count; i++)
                {
                    if (!Children[i].Consumed)
                        return false;
                }
                return true;
            }
        }

        private sealed class ExpectedNativeChild
        {
            internal ExpectedNativeChild(MethodInfo method, params object[] arguments)
            {
                Method = method;
                Arguments = arguments ?? Array.Empty<object>();
            }

            internal readonly MethodInfo Method;
            internal readonly object[] Arguments;
            internal bool Consumed;

            internal bool MatchesArguments(object[] actual) =>
                MatchesNativeArguments(Arguments, actual);
        }

        private static bool MatchesNativeArguments(object[] expected, object[] actual)
        {
            if (expected == null || expected.Length == 0)
                return actual == null || actual.Length == 0;
            if (actual == null || actual.Length != expected.Length)
                return false;
            for (int i = 0; i < expected.Length; i++)
            {
                object expectedValue = expected[i];
                object received = actual[i];
                if (expectedValue is float expectedFloat && received is float receivedFloat)
                {
                    if (expectedFloat != receivedFloat)
                        return false;
                }
                else if (expectedValue is Vector2 expectedVector && received is Vector2 receivedVector)
                {
                    if (expectedVector.x != receivedVector.x ||
                        expectedVector.y != receivedVector.y)
                        return false;
                }
                else if (!ReferenceEquals(expectedValue, received) &&
                         !(expectedValue is bool expectedBool &&
                           received is bool receivedBool &&
                           expectedBool == receivedBool))
                {
                    return false;
                }
            }
            return true;
        }
    }

    internal sealed class ObserverCameraNativePatchState
    {
        internal ObserverCameraNativePatchState(
            ObserverCameraLeaseOwner owner,
            object frame)
        {
            Owner = owner;
            Frame = frame;
        }

        internal readonly ObserverCameraLeaseOwner Owner;
        internal readonly object Frame;
    }
}
