using System;
using System.Collections.Generic;
using System.Threading;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Process-wide exclusion for native save writers and one synchronous host
    /// checkpoint capture. This gate carries no actor or save authority.
    /// </summary>
    internal static class CheckpointNativeCaptureGate
    {
        internal enum NativeStage
        {
            PlatformSaveGame,
            PlatformSaveSlotInfoAndData,
            PlatformSaveGameDataToSlot,
            SlotPrepareForSave,
            SlotToJson,
            GameSavePrepareForSave,
            GameSaveToBinary
        }

        private sealed class Entry
        {
            internal NativeStage Stage;
            internal object Slot;
            internal object Save;
            internal NativeCaptureLease Parent;
        }

        private static readonly object Sync = new object();
        private static readonly Dictionary<NativeInvocationScope, Entry> ActiveOrdinaryCalls =
            new Dictionary<NativeInvocationScope, Entry>();
        private static readonly Dictionary<NativeInvocationScope, Entry> ActiveCaptureCalls =
            new Dictionary<NativeInvocationScope, Entry>();
        private static NativeCaptureLease activeLease;
        private static NativeCapturePermit pendingPermit;

        internal static bool IsCheckpointLeaseActive
        {
            get { lock (Sync) return activeLease != null; }
        }

        // Phase D d-save1b2: the host checkpoint capture runs on the Unity main thread. Managed thread ids start at one, so
        // zero is unset. CoopMod.Awake (Bootstrap/CoopMod.cs) calls SessionLogContext.InitializeProcess, which records the
        // main thread here before any capture can run.
        private static int unityMainThreadId;

        /// <summary>
        /// Records the calling thread as the Unity main thread. The first call keeps its id; later calls change nothing.
        /// </summary>
        internal static void RecordUnityMainThread()
        {
            lock (Sync)
            {
                if (unityMainThreadId == 0) unityMainThreadId = Thread.CurrentThread.ManagedThreadId;
            }
        }

        /// <summary>
        /// Lock-free: the caller is the recorded Unity main thread. False while no main thread is recorded.
        /// </summary>
        internal static bool IsUnityMainThread
        {
            get
            {
                int recorded = Volatile.Read(ref unityMainThreadId);
                return recorded != 0 && recorded == Thread.CurrentThread.ManagedThreadId;
            }
        }

        /// <summary>
        /// Refuses unless the caller is the recorded Unity main thread. A host checkpoint capture reads Unity objects, which
        /// only that thread may touch. The drop collect appends its receipt and calls CollectDrop on that thread in one call
        /// with no yield (CombatSync.DropClaims.cs, ApplyAcceptedDropAward), so no capture lands between them. An unrecorded
        /// main thread refuses as well (fail closed).
        /// </summary>
        internal static bool TryRequireUnityMainThread(out string error)
        {
            lock (Sync)
            {
                if (unityMainThreadId == 0)
                {
                    error = "The Unity main thread is not recorded, so the native capture is refused.";
                    return false;
                }
                if (Thread.CurrentThread.ManagedThreadId != unityMainThreadId)
                {
                    error = "The native capture must run on the Unity main thread, so this capture is refused.";
                    return false;
                }
            }
            error = null;
            return true;
        }

        // Test seam: forgets the recorded main thread, so a suite can model a process that has not started its plugin.
        internal static void ForgetUnityMainThread()
        {
            lock (Sync) unityMainThreadId = 0;
        }

        internal static bool TryAcquireCheckpointLease(
            out NativeCaptureLease lease,
            out string error)
        {
            lease = null;
            error = null;
            lock (Sync)
            {
                if (activeLease != null || pendingPermit != null ||
                    ActiveOrdinaryCalls.Count != 0 ||
                    ActiveCaptureCalls.Count != 0)
                {
                    error = "Another native save or checkpoint capture is active.";
                    return false;
                }

                lease = new NativeCaptureLease(Thread.CurrentThread.ManagedThreadId);
                activeLease = lease;
                return true;
            }
        }

        /// <summary>
        /// Registers one normal native invocation, or consumes the one exact
        /// permit minted by the active checkpoint immediately before its call.
        /// </summary>
        internal static bool TryEnterNativeCall(
            NativeStage stage,
            object slot,
            object save,
            out NativeInvocationScope scope,
            out string error)
        {
            scope = null;
            error = null;
            int threadId = Thread.CurrentThread.ManagedThreadId;
            lock (Sync)
            {
                if (activeLease != null)
                {
                    NativeCapturePermit permit = pendingPermit;
                    if (permit == null || !ReferenceEquals(permit.Lease, activeLease) ||
                        permit.ThreadId != threadId || permit.Stage != stage ||
                        !ReferenceEquals(permit.Slot, slot) ||
                        !ReferenceEquals(permit.Save, save) || permit.IsConsumed)
                    {
                        error = "A native save call was refused during checkpoint capture.";
                        return false;
                    }

                    pendingPermit = null;
                    permit.MarkConsumed();
                    scope = new NativeInvocationScope(threadId, captureCall: true);
                    ActiveCaptureCalls.Add(scope, new Entry
                    {
                        Stage = stage,
                        Slot = slot,
                        Save = save,
                        Parent = activeLease
                    });
                    return true;
                }

                // A capture child may outlive an incorrectly early parent
                // cleanup. Keep ordinary writers and new captures excluded
                // until that child's exact finalizer releases its token.
                if (ActiveCaptureCalls.Count != 0)
                {
                    error = "A checkpoint serializer is still unwinding.";
                    return false;
                }

                scope = new NativeInvocationScope(threadId, captureCall: false);
                ActiveOrdinaryCalls.Add(scope, new Entry
                {
                    Stage = stage,
                    Slot = slot,
                    Save = save
                });
                return true;
            }
        }

        internal static NativeCapturePermit MintPermit(
            NativeCaptureLease lease,
            NativeStage stage,
            object slot,
            object save)
        {
            lock (Sync)
            {
                if (lease == null || lease.IsDisposed ||
                    !ReferenceEquals(activeLease, lease) ||
                    lease.ThreadId != Thread.CurrentThread.ManagedThreadId ||
                    !IsCheckpointSerializerStage(stage) ||
                    pendingPermit != null || ActiveCaptureCalls.Count != 0)
                {
                    throw new InvalidOperationException(
                        "The checkpoint serializer permit could not be issued.");
                }

                NativeCapturePermit permit = new NativeCapturePermit(
                    lease, stage, slot, save,
                    Thread.CurrentThread.ManagedThreadId);
                pendingPermit = permit;
                return permit;
            }
        }

        private static bool IsCheckpointSerializerStage(NativeStage stage)
        {
            switch (stage)
            {
                case NativeStage.SlotPrepareForSave:
                case NativeStage.SlotToJson:
                case NativeStage.GameSavePrepareForSave:
                case NativeStage.GameSaveToBinary:
                    return true;
                default:
                    return false;
            }
        }

        private static void CancelPermit(NativeCapturePermit permit)
        {
            if (permit == null)
                return;
            lock (Sync)
            {
                if (ReferenceEquals(pendingPermit, permit))
                    pendingPermit = null;
            }
        }

        private static void ReleaseLease(NativeCaptureLease lease)
        {
            if (lease == null)
                return;
            if (lease.ThreadId != Thread.CurrentThread.ManagedThreadId)
                return;
            lock (Sync)
            {
                if (ReferenceEquals(activeLease, lease))
                    activeLease = null;
                if (ReferenceEquals(pendingPermit?.Lease, lease))
                    pendingPermit = null;
            }
        }

        private static void ReleaseInvocation(NativeInvocationScope scope)
        {
            if (scope == null)
                return;
            lock (Sync)
            {
                if (scope.ThreadId != Thread.CurrentThread.ManagedThreadId)
                    return;
                if (scope.CaptureCall)
                    ActiveCaptureCalls.Remove(scope);
                else
                    ActiveOrdinaryCalls.Remove(scope);
            }
        }

        internal sealed class NativeCaptureLease : IDisposable
        {
            private int disposed;

            internal NativeCaptureLease(int threadId)
            {
                ThreadId = threadId;
            }

            internal int ThreadId { get; }
            internal bool IsDisposed => Volatile.Read(ref disposed) != 0;

            public void Dispose()
            {
                if (Thread.CurrentThread.ManagedThreadId != ThreadId)
                    return;
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                    return;
                ReleaseLease(this);
            }
        }

        internal sealed class NativeCapturePermit : IDisposable
        {
            private int consumed;
            private int disposed;

            internal NativeCapturePermit(NativeCaptureLease lease,
                NativeStage stage, object slot, object save, int threadId)
            {
                Lease = lease;
                Stage = stage;
                Slot = slot;
                Save = save;
                ThreadId = threadId;
            }

            internal NativeCaptureLease Lease { get; }
            internal NativeStage Stage { get; }
            internal object Slot { get; }
            internal object Save { get; }
            internal int ThreadId { get; }
            internal bool IsConsumed => Volatile.Read(ref consumed) != 0;

            internal void MarkConsumed() => Interlocked.Exchange(ref consumed, 1);

            public void Dispose()
            {
                if (Thread.CurrentThread.ManagedThreadId != ThreadId)
                    return;
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                    return;
                CancelPermit(this);
            }
        }

        internal sealed class NativeInvocationScope : IDisposable
        {
            private int disposed;

            internal NativeInvocationScope(int threadId, bool captureCall)
            {
                ThreadId = threadId;
                CaptureCall = captureCall;
            }

            internal int ThreadId { get; }
            internal bool CaptureCall { get; }

            public void Dispose()
            {
                if (Thread.CurrentThread.ManagedThreadId != ThreadId)
                    return;
                if (Interlocked.Exchange(ref disposed, 1) != 0)
                    return;
                ReleaseInvocation(this);
            }
        }
    }
}
