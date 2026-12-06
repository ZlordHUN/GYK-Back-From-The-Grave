using System;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Owns the received-save read through native completion and, when the
    /// audited exact first map timer is captured, its bounded pre-callback wait.
    /// A synchronous native decoder cannot be interrupted while it is running.
    /// </summary>
    internal static class ReceivedSaveNativeReadCoordinator
    {
        internal const float PreHandoffTimeoutSeconds = 30f;
        internal const float PostHandoffMapTimeoutSeconds = 30f;

        private sealed class PostHandoffMapWait
        {
            internal readonly PendingRead Operation;
            internal readonly GameSave Decoded;
            internal readonly object ClosureTarget;
            internal readonly GJCommons.VoidDelegate OnLoaded;
            internal readonly GJTimer.VoidDelegate NativeMapCallback;
            internal GJTimer.VoidDelegate NextCallback;
            internal readonly NativeReceivedSaveMapTimerContract Contract;
            internal GJTimer Timer;
            internal object RestoredWorldRoot;
            internal float Deadline;
            internal int TimerStopClaimed;

            internal PostHandoffMapWait(PendingRead operation, GameSave decoded,
                object closureTarget, GJCommons.VoidDelegate onLoaded,
                GJTimer.VoidDelegate nativeMapCallback,
                GJTimer.VoidDelegate nextCallback,
                NativeReceivedSaveMapTimerContract contract)
            {
                Operation = operation;
                Decoded = decoded;
                ClosureTarget = closureTarget;
                OnLoaded = onLoaded;
                NativeMapCallback = nativeMapCallback;
                NextCallback = nextCallback;
                Contract = contract;
                Deadline = Time.realtimeSinceStartup + PostHandoffMapTimeoutSeconds;
            }

            internal bool InstalledReferencesCurrent()
            {
                PendingRead operation = Operation;
                return !MainGame.game_started &&
                    ReferenceEquals(MainGame.me, operation.Game) &&
                    ReferenceEquals(operation.Game.world_root, operation.WorldRoot) &&
                    ReferenceEquals(operation.Binding.CapturedSlot, operation.CapturedSlot) &&
                    ReferenceEquals(operation.Slot, operation.CapturedSlot) &&
                    ReferenceEquals(operation.Game.save, Decoded) &&
                    ReferenceEquals(operation.Game.save_slot, operation.Slot) &&
                    ReferenceEquals(operation.Slot.linked_save, Decoded) &&
                    ReferenceEquals(Decoded.map, operation.DecodedMap) &&
                    string.Equals(operation.CapturedSlot.filename_no_extension,
                        operation.Filename, StringComparison.Ordinal) &&
                    operation.Binding.HasExactCapturedSource(operation.Proof,
                        operation.Materialization) &&
                    string.Equals(operation.Binding.CapturedFilename, operation.Filename,
                        StringComparison.Ordinal) &&
                    string.Equals(operation.Binding.CapturedFolder, operation.Folder,
                        StringComparison.Ordinal) && Contract.IsSnapshotCurrent(
                            ClosureTarget, operation.Binding.CapturedMenu, OnLoaded,
                            NativeMapCallback, NextCallback);
            }

            internal bool RestoredReferencesCurrent()
            {
                PendingRead operation = Operation;
                return operation.Binding.IsPostHandoffReporterTargetCurrent(() =>
                    ReferenceEquals(MainGame.me, operation.Game) &&
                    ReferenceEquals(operation.Game.world_root, operation.WorldRoot) &&
                    operation.CapturedRootsAndBoundSlotUnchanged() &&
                    Contract.IsSnapshotCurrent(ClosureTarget,
                        operation.Binding.CapturedMenu, OnLoaded,
                        NativeMapCallback, NextCallback));
            }

            internal void RestoreCapturedReferences()
            {
                PendingRead operation = Operation;
                operation.Slot.linked_save = operation.PriorLinkedSave;
                operation.Game.save_slot = operation.PriorSaveSlot;
                operation.Game.save = operation.PriorSave;
            }

            internal void InvokeNativeMapCallback()
            {
                ReceivedSaveNativeReadCoordinator.BeginNativeMapRestore(this);
            }

            internal bool BeforeDeadline() =>
                Time.realtimeSinceStartup < Deadline;

            internal void RetireRunningTimer()
            {
                Interlocked.Exchange(ref TimerStopClaimed, 1);
                lock (sync) Timer = null;
            }
        }

        private sealed class PostHandoffFinalWait
        {
            internal readonly PostHandoffMapWait MapWait;
            internal readonly GJTimer.VoidDelegate NativeCallback;
            internal GJTimer Timer;
            internal float Deadline;
            internal int State; // 0 waiting, 1 validating, 2 retired, 3 on_loaded running
            internal WorldGenerationNativeRoots ActivatedRoots;

            internal PostHandoffFinalWait(PostHandoffMapWait mapWait,
                GJTimer.VoidDelegate nativeCallback)
            {
                MapWait = mapWait;
                NativeCallback = nativeCallback;
                Deadline = Time.realtimeSinceStartup + PostHandoffMapTimeoutSeconds;
            }

            internal void InvokeNativeCallback() =>
                RunNativeStartupCallback(this);
        }

        private sealed class NativeMapCallbackScope : IDisposable
        {
            private readonly PostHandoffMapWait previous;
            internal NativeMapCallbackScope(PostHandoffMapWait mapWait)
            { previous = activeNativeMapCallback; activeNativeMapCallback = mapWait; }
            public void Dispose() { activeNativeMapCallback = previous; }
        }

        private sealed class NativeCompletionScope : IDisposable
        {
            private readonly PendingRead previous;
            private bool disposed;

            internal NativeCompletionScope(PendingRead operation)
            {
                previous = completionOperation;
                completionOperation = operation;
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                completionOperation = previous;
            }
        }

        private sealed class PendingRead
        {
            internal readonly ReceivedSaveLoadCallbackBinding Binding;
            internal readonly ReceivedSaveContentProof Proof;
            internal readonly SaveTransferManager.ReceivedTypedEntryMaterialization
                Materialization;
            internal readonly SaveSlotData CapturedSlot;
            internal readonly SaveSlotData Slot;
            internal readonly PlatformSpecific.OnGameLoadedDelegate Completion;
            internal readonly MainGame Game;
            internal readonly object WorldRoot;
            internal readonly GameSave PriorSave;
            internal readonly SaveSlotData PriorSaveSlot;
            internal readonly GameSave PriorLinkedSave;
            internal readonly string Filename;
            internal readonly string Folder;
            internal readonly float Deadline;
            internal bool IsBinary;
            internal GameSave Decoded;
            internal SerializableGameMap DecodedMap;
            internal NativeReceivedSaveMapTimerContract MapContract;
            internal bool MapWaitCaptured;
            // 0 = waiting for native timer, 1 = decoding, 2 = retired, 3 = handed off.
            internal int State;
            internal GJTimer Timer;

            internal PendingRead(ReceivedSaveLoadCallbackBinding binding,
                SaveSlotData slot, PlatformSpecific.OnGameLoadedDelegate completion,
                float deadline)
            {
                Binding = binding;
                Proof = binding.ContentProof;
                Materialization = binding.ReceivedTypedMaterialization;
                CapturedSlot = binding.CapturedSlot as SaveSlotData;
                Slot = slot;
                Completion = completion;
                Game = MainGame.me;
                WorldRoot = Game == null ? null : Game.world_root;
                PriorSave = Game == null ? null : Game.save;
                PriorSaveSlot = Game == null ? null : Game.save_slot;
                PriorLinkedSave = CapturedSlot == null ? null : CapturedSlot.linked_save;
                Filename = binding.CapturedFilename;
                Folder = binding.CapturedFolder;
                Deadline = deadline;
            }

            internal bool CapturedRootsAndBoundSlotUnchanged()
            {
                if (!ReferenceEquals(MainGame.me, Game) ||
                    !ReferenceEquals(Binding.CapturedSlot, CapturedSlot) ||
                    !Binding.HasExactCapturedSource(Proof, Materialization) ||
                    !string.Equals(CapturedSlot?.filename_no_extension, Filename,
                        StringComparison.Ordinal) ||
                    MainGame.game_started)
                    return false;

                return (Game == null ||
                    (ReferenceEquals(Game.world_root, WorldRoot) &&
                     ReferenceEquals(Game.save, PriorSave) &&
                     ReferenceEquals(Game.save_slot, PriorSaveSlot))) &&
                    ReferenceEquals(CapturedSlot?.linked_save, PriorLinkedSave);
            }

            internal bool CapturedReferencesUnchanged() =>
                ReferenceEquals(Slot, CapturedSlot) &&
                CapturedRootsAndBoundSlotUnchanged();

            internal bool SnapshotWasUsable =>
                Binding != null && (Proof != null || Materialization != null) && Slot != null &&
                Completion != null && Game != null &&
                !MainGame.game_started && !string.IsNullOrEmpty(Filename) &&
                !string.IsNullOrEmpty(Folder) &&
                ReferenceEquals(Binding.CapturedSlot, CapturedSlot) &&
                ReferenceEquals(Slot, CapturedSlot) &&
                Binding.HasExactCapturedSource(Proof, Materialization);
        }

        private static readonly object sync = new object();
        private static PendingRead pending;
        private static PostHandoffMapWait pendingMapWait;
        private static PostHandoffFinalWait pendingFinalWait;
        private static int unsupportedNativeMapContractReported;
        private static readonly GJTimer.VoidDelegate inertNativeMapCallback = delegate { };
        [ThreadStatic]
        private static PendingRead completionOperation;
        [ThreadStatic]
        private static PostHandoffMapWait activeNativeMapCallback;

        // Native new-game timer admission must not overlap a received-load
        // completion or the exact map callback that owns its continuation.
        // These are passive thread-local reads: they do not retire or adopt a
        // read operation.
        internal static bool HasActiveNativeMapTimerCaptureScope =>
            completionOperation != null || activeNativeMapCallback != null;

        /// <summary>
        /// Called by the received-only PlatformSpecific.LoadGame prefix. Capture
        /// game roots before format and campaign-policy calls, both of which may
        /// enter patched game code.
        /// </summary>
        internal static void Begin(SaveSlotData slot,
            PlatformSpecific.OnGameLoadedDelegate completion,
            ReceivedSaveLoadCallbackBinding binding)
        {
            if (binding == null)
                return;

            float startedAt = Time.realtimeSinceStartup;
            var operation = new PendingRead(binding, slot, completion,
                startedAt + PreHandoffTimeoutSeconds);

            if (!operation.SnapshotWasUsable)
            {
                Refuse(operation,
                    "The received campaign load target is no longer available.");
                return;
            }

            if (!binding.TryBeginNativeRead())
                return;

            if (operation.Materialization != null)
            {
                // The primary received-entry path already decoded this exact
                // format-1 NativeData component during typed admission. Do not
                // ask SaveSlotData or read/redecode the materialized file here.
                CheckpointManifest manifest =
                    operation.Materialization.Preparation?.Manifest;
                CheckpointBlobReference nativeData = manifest?.NativeData;
                CheckpointNativeMetadataEvidence evidence =
                    operation.Materialization.NativeMetadataEvidence;
                byte[] admittedDigest =
                    operation.Materialization.GetNativeDataDigest();
                if (nativeData == null || nativeData.FormatVersion != 1 ||
                    nativeData.ByteLength == 0UL ||
                    nativeData.ByteLength > CheckpointManifest.MaxNativeDataBytes ||
                    operation.Materialization.Preparation.NativeDataByteLength <= 0 ||
                    nativeData.ByteLength != (ulong)operation.Materialization
                        .Preparation.NativeDataByteLength ||
                    admittedDigest == null || admittedDigest.Length != 32 ||
                    !TypedCheckpointReader.BytesEqual(admittedDigest,
                        nativeData.GetHash()) ||
                    evidence == null || evidence.SourceReference == null ||
                    !evidence.SourceReference.Equals(
                        operation.Materialization.Reference) ||
                    operation.Materialization.DecodedSave == null ||
                    operation.Materialization.DecodedMap == null ||
                    !ReferenceEquals(operation.Materialization.DecodedSave.map,
                        operation.Materialization.DecodedMap) ||
                    !CheckpointNativeMaterializationStore.MustUseMaterializationIndex(
                        slot.filename_no_extension) ||
                    !string.Equals(slot.filename_no_extension,
                        operation.Materialization.MaterializedBasename,
                        StringComparison.Ordinal))
                {
                    Refuse(operation,
                        "The received checkpoint has no exact admitted binary materialization.");
                    return;
                }
                operation.IsBinary = true;
            }
            else
            {
                try
                {
                    operation.IsBinary = slot.IsBinaryFormat();
                }
                catch (Exception ex)
                {
                    Refuse(operation,
                        "The received save format could not be checked: " + ex.Message);
                    return;
                }
            }

            if (!IsBindingAndSnapshotCurrent(operation))
            {
                Refuse(operation,
                    "The received campaign load target changed before its native read.");
                return;
            }

            PendingRead previous;
            lock (sync)
            {
                previous = pending;
                pending = operation;
                if (previous != null && !ReferenceEquals(previous, operation))
                    RetireLocked(previous);
            }
            if (previous != null && !ReferenceEquals(previous, operation))
                StopOwnedTimer(previous);

            bool canUseNativeSaveType;
            try
            {
                canUseNativeSaveType = CampaignSaveManifestPatches.CanUseNativeSaveType();
            }
            catch (Exception ex)
            {
                Fail(operation,
                    "The received campaign native save boundary could not be checked: " + ex.Message);
                return;
            }

            if (!canUseNativeSaveType)
            {
                Fail(operation,
                    "The received campaign could not pass the native save boundary.");
                return;
            }

            if (!IsCurrent(operation))
            {
                Fail(operation,
                    "The received campaign load target changed during native validation.");
                return;
            }

            try
            {
                GJTimer timer = GJTimer.AddTimer(0.001f,
                    () => Start(operation));
                bool stopTimer;
                lock (sync)
                {
                    operation.Timer = timer;
                    stopTimer = !ReferenceEquals(pending, operation) ||
                        operation.State == 2;
                }
                if (stopTimer)
                    StopOwnedTimer(operation);
            }
            catch (Exception ex)
            {
                Fail(operation,
                    "The received campaign native read could not be scheduled: " + ex.Message);
            }
        }

        /// <summary>Called on Unity Update before other callback-capable work.</summary>
        internal static void Update()
        {
            PendingRead operation;
            lock (sync) operation = pending;
            if (operation == null || Time.realtimeSinceStartup < operation.Deadline)
                return;

            Fail(operation,
                "The received campaign native read did not finish within 30 seconds.");
        }

        /// <summary>
        /// Captures only the exact zero-delay map callback scheduled by the
        /// captured native completion delegate. Unrelated timer calls pass
        /// through without a wait or a callback wrapper.
        /// </summary>
        internal static object TryCaptureNativeMapTimer(float seconds,
            ref GJTimer.VoidDelegate callback)
        {
            PendingRead operation = completionOperation;
            if (operation == null || operation.State != 3 || operation.Decoded == null ||
                !ReferenceEquals(completionOperation, operation) ||
                operation.MapContract == null ||
                !operation.MapContract.Recognizes(operation.Completion, seconds, callback))
                return null;

            GJTimer.VoidDelegate nativeCallback = callback;
            GJCommons.VoidDelegate onLoaded;
            object closureTarget;
            GJTimer.VoidDelegate nextCallback;
            if (!operation.MapContract.TryInspect(operation.Completion, seconds,
                    nativeCallback, operation.Binding.CapturedMenu, out onLoaded,
                    out closureTarget, out nextCallback))
            {
                operation.Binding.TryTombstoneUnreservedPostHandoffMapTimer();
                callback = inertNativeMapCallback;
                return null;
            }

            var mapWait = new PostHandoffMapWait(operation, operation.Decoded,
                closureTarget, onLoaded, nativeCallback, nextCallback,
                operation.MapContract);
            if (!mapWait.InstalledReferencesCurrent())
            {
                operation.Binding.TryTombstoneUnreservedPostHandoffMapTimer();
                callback = inertNativeMapCallback;
                return null;
            }

            // Recognition is the ownership boundary. Any later refusal of this
            // exact callback makes it inert instead of returning it to vanilla.
            if (!operation.Binding.TryReservePostHandoffMapWait(
                    mapWait.InstalledReferencesCurrent))
            {
                callback = inertNativeMapCallback;
                return null;
            }

            if (!mapWait.InstalledReferencesCurrent() ||
                !operation.Binding.IsPostHandoffMapWaitCurrent(
                    mapWait.InstalledReferencesCurrent))
            {
                operation.Binding.TryClaimPostHandoffMapFailure();
                callback = inertNativeMapCallback;
                return null;
            }

            PostHandoffMapWait previous;
            lock (sync)
            {
                previous = pendingMapWait;
                pendingMapWait = mapWait;
                operation.MapWaitCaptured = true;
            }
            if (previous != null && !ReferenceEquals(previous, mapWait))
                RetireSupersededMapWait(previous);

            callback = new GJTimer.VoidDelegate(mapWait.InvokeNativeMapCallback);
            return mapWait;
        }

        /// <summary>
        /// Captures the exact downstream OnLoadSlot b__5 timer emitted by the
        /// already admitted b__4 map callback. It keeps the received attempt
        /// alive through generation activation and the original on_loaded call.
        /// </summary>
        internal static object TryCaptureNativeStartupTimer(float seconds,
            ref GJTimer.VoidDelegate callback)
        {
            PostHandoffMapWait mapWait = activeNativeMapCallback;
            if (mapWait == null || mapWait.Operation.Binding.CapturedWorldEntryAttempt == null ||
                !mapWait.Contract.OwnsNextCallback(seconds, callback))
                return null;

            if (!mapWait.Contract.IsNextSnapshotCurrent(callback))
            {
                callback = inertNativeMapCallback;
                FailWorldGenerationContinuation(mapWait,
                    "The received campaign startup callback became stale during map restoration.");
                return null;
            }

            mapWait.NextCallback = callback;
            if (!IsFinalContinuationCurrent(mapWait, requireRestoredRoot: false))
            {
                callback = inertNativeMapCallback;
                FailWorldGenerationContinuation(mapWait,
                    "The received campaign startup callback lost its exact installed roots.");
                return null;
            }

            var finalWait = new PostHandoffFinalWait(mapWait, callback);
            PostHandoffFinalWait previous;
            lock (sync)
            {
                previous = pendingFinalWait;
                pendingFinalWait = finalWait;
            }
            if (previous != null && !ReferenceEquals(previous, finalWait))
                RetireFinalWait(previous);
            callback = new GJTimer.VoidDelegate(finalWait.InvokeNativeCallback);
            return finalWait;
        }

        internal static void NativeMapTimerScheduled(GJTimer timer, object state)
        {
            PostHandoffFinalWait finalWait = state as PostHandoffFinalWait;
            if (finalWait != null)
            {
                NativeStartupTimerScheduled(timer, finalWait);
                return;
            }

            PostHandoffMapWait mapWait = state as PostHandoffMapWait;
            if (mapWait == null)
                return;

            if (timer == null)
            {
                FailPostHandoffMapWait(mapWait,
                    "The native campaign map restore timer could not be created.");
                return;
            }

            bool ownsPendingWait;
            lock (sync)
            {
                ownsPendingWait = ReferenceEquals(pendingMapWait, mapWait);
                if (ownsPendingWait && mapWait.Timer == null)
                    mapWait.Timer = timer;
            }
            if (!ownsPendingWait)
            {
                AbandonPostHandoffMapWait(mapWait);
                StopOwnedMapTimer(mapWait, timer);
                return;
            }

            if (!mapWait.Operation.Binding.IsPostHandoffMapWaitCurrent(
                    mapWait.InstalledReferencesCurrent))
            {
                lock (sync)
                    ownsPendingWait = ReferenceEquals(pendingMapWait, mapWait);
                if (ownsPendingWait &&
                    mapWait.Operation.Binding.IsPostHandoffMapRecoveryOwnerAndTargetCurrent(
                        mapWait.InstalledReferencesCurrent))
                {
                    FailPostHandoffMapWait(mapWait,
                        "The received campaign map restore lost live ownership before its timer was admitted.");
                    StopOwnedMapTimer(mapWait, timer);
                    return;
                }

                AbandonPostHandoffMapWait(mapWait);
                StopOwnedMapTimer(mapWait, timer);
                return;
            }

            bool attached;
            lock (sync)
                attached = ReferenceEquals(pendingMapWait, mapWait) &&
                    ReferenceEquals(mapWait.Timer, timer);
            if (!attached)
            {
                AbandonPostHandoffMapWait(mapWait);
                StopOwnedMapTimer(mapWait, timer);
            }
        }

        internal static void NativeMapTimerSchedulingFailed(Exception exception,
            object state)
        {
            PostHandoffFinalWait finalWait = state as PostHandoffFinalWait;
            if (finalWait != null)
            {
                FailFinalWait(finalWait,
                    "The received campaign startup timer failed: " +
                    (exception == null ? "unknown timer failure" : exception.Message));
                return;
            }

            PostHandoffMapWait mapWait = state as PostHandoffMapWait;
            if (mapWait == null)
                return;
            string detail = exception == null ? "unknown native timer failure" :
                exception.Message;
            FailPostHandoffMapWait(mapWait,
                "The native campaign map restore timer failed: " + detail);
        }

        private static void NativeStartupTimerScheduled(GJTimer timer,
            PostHandoffFinalWait finalWait)
        {
            if (timer == null)
            {
                FailFinalWait(finalWait,
                    "The received campaign startup timer could not be created.");
                return;
            }
            lock (sync)
            {
                if (!ReferenceEquals(pendingFinalWait, finalWait) ||
                    Volatile.Read(ref finalWait.State) != 0)
                {
                    try { timer.Stop(); } catch { }
                    return;
                }
                finalWait.Timer = timer;
            }
            if (!IsFinalContinuationCurrent(finalWait.MapWait,
                    requireRestoredRoot: false))
                FailFinalWait(finalWait,
                    "The received campaign startup timer lost its admitted native roots.");
        }

        private static bool IsFinalContinuationCurrent(PostHandoffMapWait mapWait,
            bool requireRestoredRoot)
        {
            PendingRead operation = mapWait?.Operation;
            if (operation == null || operation.State != 3 ||
                !mapWait.InstalledReferencesCurrent() ||
                operation.Binding.CapturedLoadSync == null ||
                operation.Binding.CapturedWorldEntryAttempt == null ||
                operation.Binding.CapturedWorldEntryCycle == null)
                return false;

            GameLoadSync loadSync = operation.Binding.CapturedLoadSync;
            WorldEntryLoadAttempt attempt = operation.Binding.CapturedWorldEntryAttempt;
            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session =
                transport?.WorldEntryAdmissionSession;
            if (transport == null || session == null || !attempt.MatchesSession(session) ||
                !ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) ||
                !ReferenceEquals(transport.WorldEntryAdmissionSession, session) ||
                !loadSync.IsCurrentNativeReadOwner(
                    operation.Binding.CapturedWorldEntryCycle, attempt) ||
                !transport.IsCurrentWorldEntryAttempt(attempt))
                return false;

            object restoredRoot = mapWait.RestoredWorldRoot;
            return (!requireRestoredRoot || restoredRoot != null) &&
                (!requireRestoredRoot || ReferenceEquals(operation.Game.world_root,
                    restoredRoot)) &&
                ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) &&
                loadSync.IsCurrentNativeReadOwner(
                    operation.Binding.CapturedWorldEntryCycle, attempt) &&
                mapWait.InstalledReferencesCurrent();
        }

        private static void RunNativeStartupCallback(PostHandoffFinalWait finalWait)
        {
            if (finalWait == null ||
                Interlocked.CompareExchange(ref finalWait.State, 1, 0) != 0)
                return;
            PostHandoffMapWait mapWait = finalWait.MapWait;
            if (Time.realtimeSinceStartup >= finalWait.Deadline ||
                !IsFinalContinuationCurrent(mapWait, requireRestoredRoot: true) ||
                !mapWait.Contract.IsNextSnapshotCurrent(finalWait.NativeCallback))
            {
                FailFinalWait(finalWait,
                    "The received campaign startup callback became stale before activation.");
                return;
            }

            PendingRead operation = mapWait.Operation;
            GameLoadSync loadSync = operation.Binding.CapturedLoadSync;
            WorldEntryLoadAttempt attempt = operation.Binding.CapturedWorldEntryAttempt;
            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            if (!loadSync.TryActivateWorldGenerationForNativeLoad(attempt,
                    operation.Binding.CapturedWorldEntryCycle, operation.Game,
                    mapWait.Decoded, operation.Slot,
                    out WorldGenerationNativeRoots roots) ||
                !IsFinalContinuationCurrent(mapWait, requireRestoredRoot: true) ||
                !roots.IsCurrent() ||
                !transport.IsActiveWorldGenerationCurrent(session,
                    attempt.WorldGenerationId, roots) ||
                (operation.Materialization != null &&
                 !SaveTransferManager.PromoteReceivedNativeWorld(
                     operation.Materialization, roots)) ||
                (operation.Materialization != null &&
                 !operation.Materialization.IsPassiveCurrent()))
            {
                FailFinalWait(finalWait,
                    "The admitted received save did not promote its exact native world generation.");
                return;
            }

            finalWait.ActivatedRoots = roots;
            if (Interlocked.CompareExchange(ref finalWait.State, 3, 1) != 1)
                return;
            try
            {
                finalWait.NativeCallback();
            }
            catch
            {
                FailInvokedFinalWait(finalWait,
                    "The received campaign startup callback failed after world activation.");
                throw;
            }

            CompleteFinalCallback(finalWait);
        }

        private static void CompleteFinalCallback(PostHandoffFinalWait finalWait)
        {
            if (finalWait == null ||
                Interlocked.CompareExchange(ref finalWait.State, 2, 3) != 3)
                return;
            lock (sync)
            {
                if (ReferenceEquals(pendingFinalWait, finalWait))
                    pendingFinalWait = null;
            }
            try { finalWait.Timer?.Stop(); } catch { }
            // Vanilla's continuation now carries the load to its intro, so the
            // map-restore owner's custody ends without any cleanup.
            PendingRead operation = finalWait.MapWait.Operation;
            operation.Binding.CapturedLoadSync?.ReleaseReceivedSaveMapRestore(
                operation.Binding.CapturedWorldEntryCycle,
                operation.Binding.CapturedWorldEntryAttempt);
        }

        private static void FailInvokedFinalWait(PostHandoffFinalWait finalWait,
            string reason)
        {
            if (finalWait == null ||
                Interlocked.CompareExchange(ref finalWait.State, 2, 3) != 3)
                return;
            bool owned;
            lock (sync)
            {
                owned = ReferenceEquals(pendingFinalWait, finalWait);
                if (owned) pendingFinalWait = null;
            }
            try { finalWait.Timer?.Stop(); } catch { }
            if (!owned || !IsFinalCallbackRecoveryCurrent(finalWait))
                return;

            PostHandoffMapWait mapWait = finalWait.MapWait;
            mapWait.Operation.Binding.CapturedLoadSync.FailNativeWorldGenerationActivation(
                mapWait.Operation.Binding.CapturedWorldEntryAttempt,
                mapWait.Operation.Binding.CapturedWorldEntryCycle, reason);
            FailReceivedEntryAfterNativeFailure(mapWait.Operation, reason);
        }

        private static bool IsFinalCallbackRecoveryCurrent(
            PostHandoffFinalWait finalWait)
        {
            PostHandoffMapWait mapWait = finalWait?.MapWait;
            PendingRead operation = mapWait?.Operation;
            WorldGenerationNativeRoots roots = finalWait?.ActivatedRoots;
            if (operation == null || roots == null ||
                operation.Binding.CapturedLoadSync == null ||
                operation.Binding.CapturedWorldEntryAttempt == null ||
                operation.Binding.CapturedWorldEntryCycle == null ||
                !ReferenceEquals(MainGame.me, operation.Game) ||
                !ReferenceEquals(operation.Game.save, mapWait.Decoded) ||
                !ReferenceEquals(operation.Game.save_slot, operation.Slot) ||
                !ReferenceEquals(operation.Slot.linked_save, mapWait.Decoded) ||
                !roots.IsCurrent())
                return false;

            GameLoadSync loadSync = operation.Binding.CapturedLoadSync;
            WorldEntryLoadAttempt attempt = operation.Binding.CapturedWorldEntryAttempt;
            SteamP2PManager transport = SteamP2PManager.Instance;
            ActorOperationSessionBinding session = transport?.WorldEntryAdmissionSession;
            return transport != null && session != null && attempt.MatchesSession(session) &&
                ReferenceEquals(GameLoadSync.Instance, loadSync) &&
                ReferenceEquals(SteamP2PManager.Instance, transport) &&
                ReferenceEquals(transport.ActiveWorldEntryAttempt, attempt) &&
                ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                loadSync.IsCurrentNativeReadOwner(
                    operation.Binding.CapturedWorldEntryCycle, attempt) &&
                transport.IsActiveWorldGenerationCurrent(session,
                    attempt.WorldGenerationId, roots) && roots.IsCurrent();
        }

        private static void FailFinalWait(PostHandoffFinalWait finalWait,
            string reason)
        {
            if (finalWait == null) return;
            if (Interlocked.Exchange(ref finalWait.State, 2) >= 2) return;
            bool owned;
            lock (sync)
            {
                owned = ReferenceEquals(pendingFinalWait, finalWait);
                if (owned) pendingFinalWait = null;
            }
            try { finalWait.Timer?.Stop(); } catch { }
            if (!owned || !IsFinalContinuationCurrent(finalWait.MapWait,
                    requireRestoredRoot: false))
                return;

            PendingRead operation = finalWait.MapWait.Operation;
            operation.Binding.CapturedLoadSync.FailNativeWorldGenerationActivation(
                operation.Binding.CapturedWorldEntryAttempt,
                operation.Binding.CapturedWorldEntryCycle, reason);
            FailReceivedEntryAfterNativeFailure(operation, reason);
        }

        private static void FailFinalWaitForMap(PostHandoffMapWait mapWait,
            string reason)
        {
            PostHandoffFinalWait finalWait;
            lock (sync) finalWait = pendingFinalWait;
            if (finalWait != null && ReferenceEquals(finalWait.MapWait, mapWait))
                FailFinalWait(finalWait, reason);
            else if (IsFinalContinuationCurrent(mapWait, requireRestoredRoot: false))
            {
                mapWait.Operation.Binding.CapturedLoadSync.FailNativeWorldGenerationActivation(
                    mapWait.Operation.Binding.CapturedWorldEntryAttempt,
                    mapWait.Operation.Binding.CapturedWorldEntryCycle, reason);
                FailReceivedEntryAfterNativeFailure(mapWait.Operation, reason);
            }
        }

        private static void FailWorldGenerationContinuation(PostHandoffMapWait mapWait,
            string reason)
        {
            if (mapWait == null || !IsFinalContinuationCurrent(mapWait,
                    requireRestoredRoot: false))
                return;

            PostHandoffFinalWait finalWait;
            lock (sync) finalWait = pendingFinalWait;
            if (finalWait != null && ReferenceEquals(finalWait.MapWait, mapWait))
            {
                FailFinalWait(finalWait, reason);
                return;
            }

            PendingRead operation = mapWait.Operation;
            operation.Binding.CapturedLoadSync.FailNativeWorldGenerationActivation(
                operation.Binding.CapturedWorldEntryAttempt,
                operation.Binding.CapturedWorldEntryCycle, reason);
            FailReceivedEntryAfterNativeFailure(operation, reason);
        }

        private static void RetireFinalWait(PostHandoffFinalWait finalWait)
        {
            if (finalWait == null) return;
            Interlocked.Exchange(ref finalWait.State, 2);
            lock (sync)
                if (ReferenceEquals(pendingFinalWait, finalWait))
                    pendingFinalWait = null;
            try { finalWait.Timer?.Stop(); } catch { }
        }

        /// <summary>Called from the process update before transport callbacks.</summary>
        internal static void UpdatePostHandoffMapWait()
        {
            PostHandoffMapWait mapWait;
            lock (sync) mapWait = pendingMapWait;
            if (mapWait != null && mapWait.Timer != null &&
                Time.realtimeSinceStartup >= mapWait.Deadline)
                FailPostHandoffMapWait(mapWait,
                    "The received campaign map restore did not start within 30 seconds.");

            PostHandoffFinalWait finalWait;
            lock (sync) finalWait = pendingFinalWait;
            if (finalWait != null && Time.realtimeSinceStartup >= finalWait.Deadline)
                FailFinalWait(finalWait,
                    "The received campaign startup callback did not run within 30 seconds.");
        }

        private static void BeginNativeMapRestore(PostHandoffMapWait mapWait)
        {
            if (mapWait == null)
                return;

            if (!mapWait.BeforeDeadline())
            {
                FailPostHandoffMapWait(mapWait,
                    "The received campaign map restore did not start within 30 seconds.");
                return;
            }

            if (!mapWait.Operation.Binding.TryBeginPostHandoffMapCallback(
                    mapWait.InstalledReferencesCurrent, mapWait.BeforeDeadline))
            {
                if (!mapWait.BeforeDeadline())
                    FailPostHandoffMapWait(mapWait,
                        "The received campaign map restore did not start within 30 seconds.");
                else
                {
                    bool stillPending;
                    lock (sync) stillPending = ReferenceEquals(pendingMapWait, mapWait);
                    if (stillPending &&
                        mapWait.Operation.Binding.IsPostHandoffMapRecoveryOwnerAndTargetCurrent(
                            mapWait.InstalledReferencesCurrent))
                    {
                        FailPostHandoffMapWait(mapWait,
                            "The received campaign map restore lost live ownership before it started.");
                        StopOwnedMapTimer(mapWait, mapWait.Timer);
                    }
                    else if (AbandonPostHandoffMapWait(mapWait))
                        StopOwnedMapTimer(mapWait, mapWait.Timer);
                }
                return;
            }

            lock (sync)
            {
                if (ReferenceEquals(pendingMapWait, mapWait))
                    pendingMapWait = null;
            }
            mapWait.RetireRunningTimer();

            // The scene is about to be restored: a teardown of this exact
            // cycle from here on also stops the native game.
            mapWait.Operation.Binding.CapturedLoadSync?.NoteReceivedSaveMapRestoreEntered(
                mapWait.Operation.Binding.CapturedWorldEntryCycle,
                mapWait.Operation.Binding.CapturedWorldEntryAttempt);

            // The binding is irreversibly retired before this native callback
            // can enter IncreaseProgressBar/RestoreScene or schedule its intro
            // timer. Exceptions after this point never arm recovery.
            try
            {
                using (new NativeMapCallbackScope(mapWait))
                    mapWait.NativeMapCallback();
            }
            catch
            {
                FailFinalWaitForMap(mapWait,
                    "The received campaign map restore callback failed.");
                throw;
            }
            mapWait.RestoredWorldRoot = mapWait.Operation.Game.world_root;
            PostHandoffFinalWait finalWait;
            lock (sync) finalWait = pendingFinalWait;
            if (finalWait != null && ReferenceEquals(finalWait.MapWait, mapWait) &&
                !IsFinalContinuationCurrent(mapWait, requireRestoredRoot: true))
                FailFinalWait(finalWait,
                    "The received campaign changed during native map restoration.");
        }

        private static bool IsExactMapWaitOwner(PostHandoffMapWait mapWait,
            GameLoadSync expectedSync, object expectedCycle,
            WorldEntryLoadAttempt expectedAttempt)
        {
            PendingRead operation = mapWait?.Operation;
            return operation != null && operation.State == 3 &&
                ReferenceEquals(operation.Binding.CapturedLoadSync, expectedSync) &&
                ReferenceEquals(operation.Binding.CapturedWorldEntryCycle, expectedCycle) &&
                ReferenceEquals(operation.Binding.CapturedWorldEntryAttempt, expectedAttempt) &&
                ReferenceEquals(operation.Binding.CapturedSlot, operation.CapturedSlot) &&
                ReferenceEquals(operation.Decoded, mapWait.Decoded) &&
                ReferenceEquals(operation.DecodedMap, mapWait.Decoded.map);
        }

        private static void FailPostHandoffMapWait(PostHandoffMapWait mapWait,
            string reason)
        {
            if (mapWait == null)
                return;

            lock (sync)
            {
                if (!ReferenceEquals(pendingMapWait, mapWait))
                    return;
            }
            if (!mapWait.Operation.Binding.TryClaimPostHandoffMapFailure())
                return;

            lock (sync)
            {
                if (!ReferenceEquals(pendingMapWait, mapWait))
                    return;
                pendingMapWait = null;
            }

            // Tombstone and detach before Stop: the native timer can reenter,
            // throw, or invoke its captured delegate while being stopped.
            StopOwnedMapTimer(mapWait, mapWait.Timer);
            ConcludePostHandoffMapFailure(mapWait.Operation,
                ReportPostHandoffMapFailure(mapWait, reason), reason);
            if (mapWait.Operation.Materialization != null)
                SaveTransferManager.RetireReceivedNativeEntryAfterHandoffFailure(
                    mapWait.Operation.Materialization,
                    mapWait.Operation.Binding.CapturedWorldEntryCycle);
            else
                FailReceivedEntryAfterNativeFailure(mapWait.Operation, reason);
        }

        // The legacy lane's lobby route (references restored, presentation
        // unwound, lobby reopened) takes a failure only while its attempt still
        // stands. When it refuses, as when the host left, nothing else would
        // end the load: the exact cycle fails and the map-restore owner tears
        // it down. When it accepts, the owner's custody simply ends. A typed
        // received entry's reporter already fails the exact cycle itself, and
        // its refusal means its recovery scope was replaced, so that refusal
        // reports nothing over the successor. All of it is fenced to the exact
        // captured cycle and attempt.
        private static void ConcludePostHandoffMapFailure(PendingRead operation,
            bool reported, string reason)
        {
            GameLoadSync loadSync = operation?.Binding.CapturedLoadSync;
            object cycle = operation?.Binding.CapturedWorldEntryCycle;
            WorldEntryLoadAttempt attempt = operation?.Binding.CapturedWorldEntryAttempt;
            if (loadSync == null || cycle == null || attempt == null)
                return;
            if (reported)
                loadSync.ReleaseReceivedSaveMapRestore(cycle, attempt);
            else if (!operation.Binding.IsReceivedTypedMaterializationBinding)
                loadSync.FailNativeWorldGenerationActivation(attempt, cycle, reason);
        }

        private static bool AbandonPostHandoffMapWait(PostHandoffMapWait mapWait)
        {
            if (mapWait == null)
                return false;

            bool claimed = mapWait.Operation.Binding.TryClaimPostHandoffMapFailure();
            lock (sync)
            {
                if (ReferenceEquals(pendingMapWait, mapWait))
                    pendingMapWait = null;
            }
            return claimed;
        }

        private static void RetireSupersededMapWait(PostHandoffMapWait mapWait)
        {
            AbandonPostHandoffMapWait(mapWait);
            StopOwnedMapTimer(mapWait, mapWait.Timer);
        }

        private static bool ReportPostHandoffMapFailure(PostHandoffMapWait mapWait,
            string reason)
        {
            return mapWait.Operation.Binding.TryReportPostHandoffMapFailure(
                mapWait.InstalledReferencesCurrent,
                mapWait.RestoreCapturedReferences,
                mapWait.RestoredReferencesCurrent,
                reason);
        }

        private static void FailReceivedEntryAfterNativeFailure(
            PendingRead operation, string reason)
        {
            if (operation?.Materialization == null) return;
            SaveTransferManager.FailReceivedNativeEntryAfterHandoff(
                operation.Materialization,
                operation.Binding.CapturedWorldEntryCycle, reason);
        }

        private static void StopOwnedMapTimer(PostHandoffMapWait mapWait,
            GJTimer timer)
        {
            if (mapWait == null || timer == null ||
                Interlocked.CompareExchange(ref mapWait.TimerStopClaimed, 1, 0) != 0)
                return;
            lock (sync)
                if (ReferenceEquals(mapWait.Timer, timer))
                    mapWait.Timer = null;
            try { timer.Stop(); }
            catch (Exception ex)
            {
                try
                {
                    GraveyardKeeperCoop.CoopMod.Logger.LogWarning(
                        "[SaveTransfer] Could not stop the captured native map timer: " +
                        ex.Message);
                }
                catch { }
            }
        }

        /// <summary>
        /// Resolves a world-entry failure only for the exact cycle that still
        /// owns an admitted, pre-handoff received read. Retire before invoking
        /// its captured failure callback, which may reset the cycle reentrantly.
        /// </summary>
        internal static bool TryAbortPendingForWorldEntry(GameLoadSync expectedSync,
            object expectedCycle, WorldEntryLoadAttempt expectedAttempt, string reason)
        {
            if (expectedSync == null || expectedCycle == null || expectedAttempt == null ||
                !ReferenceEquals(GameLoadSync.Instance, expectedSync) ||
                !expectedSync.IsCurrentNativeReadOwner(expectedCycle, expectedAttempt))
                return false;

            PendingRead operation;
            lock (sync) operation = pending;
            if (operation == null || operation.State >= 2 ||
                !ReferenceEquals(operation.Binding.CapturedLoadSync, expectedSync) ||
                !ReferenceEquals(operation.Binding.CapturedWorldEntryCycle, expectedCycle) ||
                !ReferenceEquals(operation.Binding.CapturedWorldEntryAttempt, expectedAttempt))
                return false;

            Func<bool> capturedTargetUnchanged =
                operation.CapturedRootsAndBoundSlotUnchanged;
            if (!operation.Binding.IsNativeReadRecoveryOwnerAndTargetCurrent(
                    capturedTargetUnchanged))
                return false;

            lock (sync)
            {
                if (!ReferenceEquals(pending, operation) || operation.State >= 2 ||
                    !ReferenceEquals(operation.Binding.CapturedLoadSync, expectedSync) ||
                    !ReferenceEquals(operation.Binding.CapturedWorldEntryCycle, expectedCycle) ||
                    !ReferenceEquals(operation.Binding.CapturedWorldEntryAttempt, expectedAttempt) ||
                    !ReferenceEquals(GameLoadSync.Instance, expectedSync) ||
                    !expectedSync.IsCurrentNativeReadOwner(expectedCycle, expectedAttempt))
                    return false;
                // Retire before any binding ownership, profile, target, or
                // reporter callback. Those checks can reenter this lifecycle.
                RetireLocked(operation);
            }

            StopOwnedTimer(operation);
            // If recovery ownership disappears after the precheck, report that
            // refusal to FailWorldEntry; its caller rechecks the exact cycle
            // before mutating failure state.
            return operation.Binding.TryFailNativeReadForWorldEntry(reason,
                capturedTargetUnchanged);
        }

        /// <summary>
        /// Aborts only the exact admitted first-map-timer wait. Native completion
        /// has already run, so this path restores references only if that same
        /// attempt still owns all three installed references.
        /// </summary>
        internal static bool TryAbortPostHandoffMapWaitForWorldEntry(
            GameLoadSync expectedSync, object expectedCycle,
            WorldEntryLoadAttempt expectedAttempt, string reason)
        {
            if (expectedSync == null || expectedCycle == null || expectedAttempt == null ||
                !ReferenceEquals(GameLoadSync.Instance, expectedSync) ||
                !expectedSync.IsCurrentNativeReadOwner(expectedCycle, expectedAttempt))
                return false;

            PostHandoffMapWait mapWait;
            lock (sync) mapWait = pendingMapWait;
            if (!IsExactMapWaitOwner(mapWait, expectedSync, expectedCycle, expectedAttempt))
            {
                // The map callback may already have run. Its held startup
                // timer is retired so it can never start the native game for
                // a failed cycle, and the failure goes on to the map-restore
                // owner, which tears the load down.
                RetireHeldStartupWaitForWorldEntry(expectedSync, expectedCycle,
                    expectedAttempt);
                return false;
            }
            if (!mapWait.Operation.Binding.IsPostHandoffMapRecoveryOwnerAndTargetCurrent(
                    mapWait.InstalledReferencesCurrent))
                return false;

            if (!mapWait.Operation.Binding.TryClaimPostHandoffMapFailure())
                return false;
            lock (sync)
            {
                if (!ReferenceEquals(pendingMapWait, mapWait))
                    return false;
                pendingMapWait = null;
            }

            StopOwnedMapTimer(mapWait, mapWait.Timer);
            bool reported = ReportPostHandoffMapFailure(mapWait, reason);
            // The lobby route handled it: no owner is left to tear anything
            // down. A refusal falls through to the caller's failure latch,
            // which hands it to the map-restore owner.
            if (reported)
                expectedSync.ReleaseReceivedSaveMapRestore(expectedCycle, expectedAttempt);
            return reported;
        }

        // Retires only the exact cycle's still-waiting startup timer; one that
        // is validating or running native code owns its own outcome.
        private static void RetireHeldStartupWaitForWorldEntry(GameLoadSync expectedSync,
            object expectedCycle, WorldEntryLoadAttempt expectedAttempt)
        {
            PostHandoffFinalWait finalWait;
            lock (sync) finalWait = pendingFinalWait;
            if (finalWait == null ||
                !IsExactMapWaitOwner(finalWait.MapWait, expectedSync, expectedCycle,
                    expectedAttempt) ||
                Interlocked.CompareExchange(ref finalWait.State, 2, 0) != 0)
                return;
            lock (sync)
                if (ReferenceEquals(pendingFinalWait, finalWait))
                    pendingFinalWait = null;
            try { finalWait.Timer?.Stop(); } catch { }
        }

        private static void Start(PendingRead operation)
        {
            lock (sync)
            {
                if (!ReferenceEquals(pending, operation) || operation.State != 0)
                    return;
                operation.State = 1;
            }

            if (!IsCurrent(operation))
            {
                Fail(operation, FailureFor(operation,
                    "The received campaign native read became stale."));
                return;
            }

            if (operation.Materialization != null)
            {
                StartAdmittedMaterialization(operation);
                return;
            }

            byte[] bytes;
            if (!operation.Binding.TryReadMatchingBytes(
                    () => IsCapturedTargetCurrent(operation), out bytes))
            {
                Fail(operation,
                    "The received save bytes could not be read with their captured proof.");
                return;
            }

            if (!IsCurrent(operation))
            {
                Fail(operation, FailureFor(operation,
                    "The received campaign changed during its native read."));
                return;
            }

            GameSave decoded = null;
            string decodeFailure = null;
            NativeSaveDecodePermit permit = null;
            try
            {
                if (operation.IsBinary)
                {
                    NativeSaveBinaryPreflight.Profile profile = null;
                    string preflightError = null;
                    if (!NativeSaveDecodePermit.TryBegin(bytes,
                            () => IsCurrent(operation),
                            () => NativeSaveIngressProfile.TryGetBinaryProfile(
                                out profile, out preflightError) &&
                                NativeSaveBinaryPreflight.TryValidate(
                                    bytes, profile, out preflightError),
                            out permit, out string permitError))
                        throw new InvalidDataException(string.IsNullOrEmpty(preflightError)
                            ? permitError : preflightError);
                    decoded = GameSave.FromBinary(bytes);
                }
                else
                {
                    if (!TryDecodeLegacyJsonBytes(bytes, out string json, out string jsonError))
                        throw new InvalidDataException(jsonError);

                    NativeSaveBinaryPreflight.TypeShape jsonShape = null;
                    string preflightError = null;
                    if (!NativeSaveDecodePermit.TryBegin(json,
                            () => IsCurrent(operation),
                            () => NativeSaveIngressProfile.TryGetLegacyJsonShape(
                                out jsonShape, out preflightError) &&
                                NativeSaveJsonPreflight.TryValidate(
                                    json, jsonShape, out preflightError),
                            out permit, out string permitError))
                        throw new InvalidDataException(string.IsNullOrEmpty(preflightError)
                            ? permitError : preflightError);
                    decoded = GameSave.FromJSON(json);
                }

                string completionError = decoded == null
                    ? "native save decoder returned no save data" : null;
                if (decoded == null || !permit.TryComplete(decoded, out completionError))
                    throw new InvalidDataException(string.IsNullOrEmpty(completionError)
                        ? "native save decoder returned no admitted result" : completionError);
                if (!CampaignSaveManifestPatches.CanUseSave(decoded))
                    throw new InvalidDataException(
                        "decoded native save failed its full campaign graph admission");
            }
            catch (Exception ex)
            {
                decodeFailure = "The received campaign save could not pass bounded native admission: " +
                    ex.Message;
            }
            finally
            {
                // Release the one-use allowance before any failure callback can
                // reenter another load path.
                permit?.Dispose();
            }

            if (!string.IsNullOrEmpty(decodeFailure))
            {
                Fail(operation, decodeFailure);
                return;
            }

            if (decoded == null)
            {
                Fail(operation,
                    "The received campaign decoder returned no save data.");
                return;
            }

            // The decoded map reference is immutable for this received attempt,
            // including across callback-capable DLC admission queries.
            operation.Decoded = decoded;
            operation.DecodedMap = decoded.map;

            if (!IsCurrent(operation))
            {
                Fail(operation, FailureFor(operation,
                    "The received campaign changed during native decoding."));
                return;
            }

            ReceivedSaveDlcAdmission dlcAdmission;
            if (!ReceivedSaveDlcAdmission.TryCapture(decoded, out dlcAdmission))
            {
                Fail(operation,
                    "The received campaign has no native phrase list for DLC admission.");
                return;
            }

            string dlcFailure;
            if (!TryPreflightDlcRequirements(operation, decoded, dlcAdmission,
                    out dlcFailure))
            {
                Fail(operation, dlcFailure);
                return;
            }

            Handoff(operation, decoded, dlcAdmission);
        }

        private static void StartAdmittedMaterialization(PendingRead operation)
        {
            SaveTransferManager.ReceivedTypedEntryMaterialization materialization =
                operation.Materialization;
            GameSave decoded = materialization?.DecodedSave;
            SerializableGameMap decodedMap = materialization?.DecodedMap as SerializableGameMap;
            if (materialization == null || decoded == null || decodedMap == null ||
                !ReferenceEquals(decoded.map, decodedMap) ||
                !ReferenceEquals(operation.Binding.ReceivedTypedMaterialization,
                    materialization) ||
                !SaveTransferManager.IsReceivedTypedMaterializationCurrent(
                    materialization) ||
                !materialization.IsPassiveCurrent() ||
                !IsCurrent(operation))
            {
                Fail(operation,
                    "The received checkpoint's admitted native graph changed before handoff.");
                return;
            }

            operation.Decoded = decoded;
            operation.DecodedMap = decodedMap;
            if (!SaveTransferManager.TryGetReceivedTypedMaterializationDlcAdmission(
                    materialization, out ReceivedSaveDlcAdmission dlcAdmission) ||
                !dlcAdmission.IsUnchanged(decoded) ||
                !IsDecodedMapCurrent(operation, decoded))
            {
                Fail(operation,
                    "The received checkpoint's admitted DLC state is no longer current.");
                return;
            }

            string dlcFailure;
            if (!TryPreflightDlcRequirements(operation, decoded, dlcAdmission,
                    out dlcFailure) ||
                !SaveTransferManager.IsReceivedTypedMaterializationDlcCurrent(
                    materialization, checkAvailability: false) ||
                !materialization.IsPassiveCurrent())
            {
                Fail(operation, string.IsNullOrEmpty(dlcFailure)
                    ? "The received checkpoint's DLC admission became stale."
                    : dlcFailure);
                return;
            }

            Handoff(operation, decoded, dlcAdmission);
        }

        private static bool TryDecodeLegacyJsonBytes(byte[] bytes,
            out string json, out string error)
        {
            json = null;
            error = "legacy native JSON bytes are absent or exceed their strict UTF-8 bounds";
            if (bytes == null || bytes.Length == 0 ||
                bytes.Length > NativeSaveBinaryPreflight.MaxBytes)
                return false;

            int offset = bytes.Length >= 3 && bytes[0] == 0xef &&
                bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
            try
            {
                json = new UTF8Encoding(false, true).GetString(bytes, offset, bytes.Length - offset);
                if (string.IsNullOrEmpty(json) ||
                    Encoding.UTF8.GetByteCount(json) > NativeSaveBinaryPreflight.MaxBytes)
                {
                    json = null;
                    return false;
                }
                error = string.Empty;
                return true;
            }
            catch (DecoderFallbackException)
            {
                error = "legacy native JSON is not strict UTF-8";
                return false;
            }
        }

        private static bool TryPreflightDlcRequirements(PendingRead operation,
            GameSave decoded, ReceivedSaveDlcAdmission admission, out string failure)
        {
            failure = null;
            for (int i = 0; i < admission.RequirementCount; i++)
            {
                if (!IsCurrent(operation))
                {
                    failure = FailureFor(operation,
                        "The received campaign load target changed during native DLC preflight.");
                    return false;
                }
                if (!admission.IsUnchanged(decoded) ||
                    !IsDecodedMapCurrent(operation, decoded))
                {
                    failure = "The detached received campaign changed during native DLC preflight.";
                    return false;
                }

                DLCEngine.DLCVersion requirement = admission.RequirementAt(i);
                bool available = false;
                Exception availabilityFailure = null;
                try
                {
                    // This native query may synchronously log through Unity's
                    // callback-capable ILogHandler, so every result is treated
                    // as an untrusted reentrancy boundary.
                    available = DLCEngine.IsDLCAvailable(requirement);
                }
                catch (Exception ex)
                {
                    availabilityFailure = ex;
                }

                if (!IsCurrent(operation))
                {
                    failure = FailureFor(operation,
                        "The received campaign load target changed during native DLC preflight.");
                    return false;
                }
                if (!admission.IsUnchanged(decoded) ||
                    !IsDecodedMapCurrent(operation, decoded))
                {
                    failure = "The detached received campaign changed during native DLC preflight.";
                    return false;
                }
                if (availabilityFailure != null)
                {
                    failure = "Native DLC availability could not be checked for " +
                        ReceivedSaveDlcAdmission.PackName(requirement) + " (" + requirement + "): " +
                        availabilityFailure.Message;
                    return false;
                }
                if (!available)
                {
                    failure = "The received campaign requires unavailable native DLC " +
                        ReceivedSaveDlcAdmission.PackName(requirement) + " (" + requirement + ").";
                    return false;
                }
            }

            // The no-requirement path performs no DLC query, but still closes
            // the callback-capable owner and detached-list checks before handoff.
            if (!IsCurrent(operation))
            {
                failure = FailureFor(operation,
                    "The received campaign load target changed during native DLC preflight.");
                return false;
            }
            if (!admission.IsUnchanged(decoded) ||
                !IsDecodedMapCurrent(operation, decoded))
            {
                failure = "The detached received campaign changed during native DLC preflight.";
                return false;
            }
            return true;
        }

        private static void Handoff(PendingRead operation, GameSave decoded,
            ReceivedSaveDlcAdmission dlcAdmission)
        {
            operation.MapContract = NativeReceivedSaveMapTimerContract.Create(
                operation.Completion, operation.Binding.CapturedMenu);
            if (!operation.MapContract.Supported ||
                !operation.MapContract.IsInitialClosureCurrent())
            {
                Fail(operation,
                    "The installed native received-load callback contract is unsupported.");
                if (Interlocked.Exchange(ref unsupportedNativeMapContractReported, 1) == 0)
                {
                    try
                    {
                        GraveyardKeeperCoop.CoopMod.Logger.LogWarning(
                            "[SaveTransfer] Received-load handoff refused because the installed native callback contract is unsupported.");
                    }
                    catch { }
                }
                return;
            }

            bool consumed;
            bool retiredWithoutHandoff = false;
            lock (sync)
            {
                if (!ReferenceEquals(pending, operation) || operation.State != 1)
                    return;

                consumed = operation.Binding.TryConsumeNativeRead(() =>
                    IsBeforeDeadline(operation) && IsCapturedTargetCurrent(operation) &&
                    IsDecodedMapCurrent(operation, decoded) &&
                    dlcAdmission.IsUnchanged(decoded) &&
                    operation.MapContract.IsInitialClosureCurrent() &&
                    ReferenceEquals(pending, operation) && operation.State == 1,
                    // This final predicate is deliberately passive: it closes
                    // the reentrancy gap after owner/target delegates have run
                    // and immediately before the binding's terminal CAS.
                    () => IsBeforeDeadline(operation) &&
                        IsCapturedTargetCurrent(operation) &&
                        IsDecodedMapCurrent(operation, decoded) &&
                        dlcAdmission.IsUnchanged(decoded) &&
                        operation.MapContract.IsInitialClosureCurrent() &&
                        ReferenceEquals(pending, operation) && operation.State == 1);
                if (!consumed)
                {
                    RetireLocked(operation);
                    retiredWithoutHandoff = true;
                }
                else
                {
                    // This is the irreversible native success boundary. Retire
                    // the watchdog before touching native references or forwarding.
                    operation.State = 3;
                    pending = null;
                }
            }

            if (retiredWithoutHandoff)
            {
                StopOwnedTimer(operation);
                Refuse(operation,
                    FailureFor(operation,
                        "The received campaign changed before native completion."));
                return;
            }

            if (operation.Materialization != null &&
                (!SaveTransferManager.MarkReceivedNativeHandoff(
                    operation.Materialization) ||
                 !operation.Materialization.IsPassiveCurrent() ||
                 !dlcAdmission.IsUnchanged(decoded) ||
                 !IsDecodedMapCurrent(operation, decoded) ||
                 !operation.Binding.HasExactCapturedSource(operation.Proof,
                    operation.Materialization) ||
                 !ReferenceEquals(operation.Game.save, operation.PriorSave) ||
                 !ReferenceEquals(operation.Game.save_slot,
                    operation.PriorSaveSlot) ||
                 !ReferenceEquals(operation.Game.world_root, operation.WorldRoot) ||
                 !ReferenceEquals(operation.Slot.linked_save,
                    operation.PriorLinkedSave)))
            {
                const string handoffFailure =
                    "The received checkpoint lost its exact native handoff target.";
                FailReceivedEntryAfterNativeFailure(operation, handoffFailure);
                return;
            }

            operation.Decoded = decoded;

            try
            {
                if (operation.Materialization != null &&
                    (!operation.Materialization.IsPassiveCurrent() ||
                     !dlcAdmission.IsUnchanged(decoded) ||
                     !IsDecodedMapCurrent(operation, decoded) ||
                     !operation.Binding.HasExactCapturedSource(operation.Proof,
                        operation.Materialization)))
                {
                    FailReceivedEntryAfterNativeFailure(operation,
                        "The received checkpoint changed immediately before native completion.");
                    return;
                }
                // An existing-save client's pre-handoff owner keeps custody
                // until the first native reference write: before it, a failure
                // the pending read's recovery could not claim (the host left)
                // had no other owner, and nothing native needs undoing.
                operation.Binding.CapturedLoadSync?.ReleasePreHandoffReceivedSave(
                    operation.Binding.CapturedWorldEntryCycle,
                    operation.Binding.CapturedWorldEntryAttempt);
                operation.Slot.linked_save = decoded;
                operation.Game.save_slot = operation.Slot;
                using (new NativeCompletionScope(operation))
                    operation.Completion(decoded);
            }
            catch (Exception ex)
            {
                // Native completion failures before an exact map timer is
                // admitted remain native failures and never roll back here.
                try
                {
                    GraveyardKeeperCoop.CoopMod.Logger.LogWarning(
                        "[SaveTransfer] Native received-save completion callback failed after handoff: " +
                        ex.Message);
                }
                catch { }
                FailReceivedEntryAfterNativeFailure(operation,
                    "The received checkpoint native completion callback failed.");
                return;
            }

            if (operation.Materialization != null)
            {
                if (!operation.MapWaitCaptured)
                    FailReceivedEntryAfterNativeFailure(operation,
                        "The native completion callback did not emit its exact map-restore timer.");
            }
        }

        private static bool IsCurrent(PendingRead operation)
        {
            if (!IsBeforeDeadline(operation) || !IsLive(operation))
                return false;
            bool current = operation.Binding.IsNativeReadOwnerAndTargetCurrent() &&
                IsCapturedTargetCurrent(operation) &&
                (operation.Decoded == null ||
                 IsDecodedMapCurrent(operation, operation.Decoded));
            return current && IsBeforeDeadline(operation) && IsLive(operation);
        }

        private static bool IsDecodedMapCurrent(PendingRead operation,
            GameSave decoded) => operation != null && decoded != null &&
                ReferenceEquals(operation.Decoded, decoded) &&
                ReferenceEquals(decoded.map, operation.DecodedMap);

        private static bool IsBindingAndSnapshotCurrent(PendingRead operation)
        {
            return operation.Binding.IsNativeReadOwnerAndTargetCurrent() &&
                IsCapturedTargetCurrent(operation);
        }

        private static bool IsCapturedTargetCurrent(PendingRead operation) =>
            operation.CapturedReferencesUnchanged() &&
            ReferenceEquals(operation.Binding.CapturedSlot, operation.Slot) &&
            string.Equals(operation.Binding.CapturedFilename, operation.Filename,
                StringComparison.Ordinal) &&
            string.Equals(operation.Binding.CapturedFolder, operation.Folder,
                StringComparison.Ordinal) &&
            operation.Binding.HasExactCapturedSource(operation.Proof,
                operation.Materialization);

        private static bool IsBeforeDeadline(PendingRead operation) =>
            Time.realtimeSinceStartup < operation.Deadline;

        private static bool IsLive(PendingRead operation)
        {
            lock (sync)
                return ReferenceEquals(pending, operation) && operation.State < 2;
        }

        private static string FailureFor(PendingRead operation, string message) =>
            IsBeforeDeadline(operation) ? message :
                "The received campaign native read did not finish within 30 seconds.";

        private static void Fail(PendingRead operation, string reason)
        {
            if (operation == null)
                return;

            bool current;
            lock (sync)
            {
                current = ReferenceEquals(pending, operation) && operation.State < 2;
                if (current)
                    RetireLocked(operation);
            }

            if (!current)
                return;

            StopOwnedTimer(operation);
            Refuse(operation, reason);
        }

        private static void Refuse(PendingRead operation, string reason)
        {
            if (operation == null)
                return;

            Func<bool> capturedTargetUnchanged =
                operation.CapturedRootsAndBoundSlotUnchanged;
            if (operation.Binding.IsNativeReadOwnerAndTargetCurrent())
            {
                operation.Binding.FailNativeReadIfCurrent(reason,
                    capturedTargetUnchanged);
                return;
            }

            operation.Binding.TryFailNativeReadForWorldEntry(reason,
                capturedTargetUnchanged);
        }

        private static void RetireLocked(PendingRead operation)
        {
            if (operation.State >= 2)
                return;
            operation.State = 2;
            if (ReferenceEquals(pending, operation))
                pending = null;
        }

        private static void StopOwnedTimer(PendingRead operation)
        {
            GJTimer timer = operation.Timer;
            if (timer == null)
                return;
            try { timer.Stop(); }
            catch (Exception ex)
            {
                try
                {
                    GraveyardKeeperCoop.CoopMod.Logger.LogWarning(
                        "[SaveTransfer] Could not stop the captured native-read timer: " + ex.Message);
                }
                catch { }
            }
        }
    }
}
