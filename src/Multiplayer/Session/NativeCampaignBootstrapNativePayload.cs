using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using GraveyardKeeperCoop.Multiplayer.Operations;
using GraveyardKeeperCoop.Multiplayer.Persistence;
using GraveyardKeeperCoop.Network;
using GraveyardKeeperCoop.Patches;
using GraveyardKeeperCoop.UI;
using Steamworks;
using UnityEngine;

namespace GraveyardKeeperCoop.Multiplayer
{
    /// <summary>
    /// Capture-only ownership for the actual native initial null-slot save
    /// graph. It has no manifest, revision, install, or startup authority.
    /// </summary>
    internal static partial class NativeCampaignBootstrapCoordinator
    {
        private static readonly UTF8Encoding NativeInfoUtf8 =
            new UTF8Encoding(false, true);
        private static readonly object NativePayloadShapesCacheGate = new object();
        private static NativeCampaignBootstrapIngress.NativePayloadShapes nativePayloadShapes;
        private static NativePayloadShapesAdmissionSnapshot nativePayloadShapesAdmissionSnapshot;
        private static long nativePayloadShapesCacheGeneration;
#if NATIVE_BOOTSTRAP_BOUNDARY_TEST
        private static int nativeInfoByteCopyCountForTest;
        private static int nativeMapCandidateAllocationCountForTest;
        private static int nativeMapFieldSnapshotAllocationCountForTest;
        private static int nativeMapBinaryFragmentAllocationCountForTest;
        private static int nativeInitialGameSaveSnapshotAllocationCountForTest;
        private static int nativeInitialGameSaveFrameAllocationCountForTest;
        private static int nativePayloadShapeFullInspectionCountForTest;
        internal static int NativeInfoByteCopyCountForTest =>
            Volatile.Read(ref nativeInfoByteCopyCountForTest);
        internal static void ResetNativeInfoByteCopyCountForTest() =>
            Interlocked.Exchange(ref nativeInfoByteCopyCountForTest, 0);
        internal static int NativeMapCandidateAllocationCountForTest =>
            Volatile.Read(ref nativeMapCandidateAllocationCountForTest);
        internal static void ResetNativeMapCandidateAllocationCountForTest() =>
            Interlocked.Exchange(ref nativeMapCandidateAllocationCountForTest, 0);
        internal static int NativeMapFieldSnapshotAllocationCountForTest =>
            Volatile.Read(ref nativeMapFieldSnapshotAllocationCountForTest);
        internal static void ResetNativeMapFieldSnapshotAllocationCountForTest() =>
            Interlocked.Exchange(ref nativeMapFieldSnapshotAllocationCountForTest, 0);
        internal static int NativeMapBinaryFragmentAllocationCountForTest =>
            Volatile.Read(ref nativeMapBinaryFragmentAllocationCountForTest);
        internal static void ResetNativeMapBinaryFragmentAllocationCountForTest() =>
            Interlocked.Exchange(ref nativeMapBinaryFragmentAllocationCountForTest, 0);
        internal static int NativeInitialGameSaveSnapshotAllocationCountForTest =>
            Volatile.Read(ref nativeInitialGameSaveSnapshotAllocationCountForTest);
        internal static void ResetNativeInitialGameSaveSnapshotAllocationCountForTest() =>
            Interlocked.Exchange(ref nativeInitialGameSaveSnapshotAllocationCountForTest, 0);
        internal static int NativeInitialGameSaveFrameAllocationCountForTest =>
            Volatile.Read(ref nativeInitialGameSaveFrameAllocationCountForTest);
        internal static void ResetNativeInitialGameSaveFrameAllocationCountForTest() =>
            Interlocked.Exchange(ref nativeInitialGameSaveFrameAllocationCountForTest, 0);
        internal static int NativePayloadShapeFullInspectionCountForTest =>
            Volatile.Read(ref nativePayloadShapeFullInspectionCountForTest);
        internal static void ResetNativePayloadShapeFullInspectionCountForTest() =>
            Interlocked.Exchange(ref nativePayloadShapeFullInspectionCountForTest, 0);

        internal static bool RefreshNativePayloadShapesForTest(out string error)
        {
            Interlocked.Increment(ref nativePayloadShapeFullInspectionCountForTest);
            if (!NativeCampaignBootstrapIngress.TryResolveNativePayloadShapes(
                    out NativeCampaignBootstrapIngress.NativePayloadShapes refreshed,
                    out error) ||
                !NativePayloadShapesAdmissionSnapshot.TryCreate(refreshed,
                    out NativePayloadShapesAdmissionSnapshot snapshot, out error) ||
                !snapshot.Matches(refreshed) ||
                !IsNativePayloadConstructionImageContentCurrent(refreshed,
                    out error))
                return false;

            lock (NativePayloadShapesCacheGate)
            {
                nativePayloadShapes = refreshed;
                nativePayloadShapesAdmissionSnapshot = snapshot;
                nativePayloadShapesCacheGeneration = unchecked(
                    nativePayloadShapesCacheGeneration + 1L);
            }
            error = string.Empty;
            return true;
        }
#endif
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
        [ThreadStatic]
        private static int nativeBootstrapH1PassiveFenceCallsForTest;
        internal static int NativeBootstrapH1PassiveFenceCallsForTest =>
            Volatile.Read(ref nativeBootstrapH1PassiveFenceCallsForTest);
#endif

        [ThreadStatic]
        private static NativePayloadOwner executingNativePayloadAction;
        [ThreadStatic]
        private static NativePayloadOwner executingNativePayloadSave;
        [ThreadStatic]
        private static NativePayloadOwner executingNativePayloadDelay;
        [ThreadStatic]
        private static NativePayloadFilenameCallScope executingNativePayloadFilename;
#if NATIVE_BOOTSTRAP_BOUNDARY_TEST
        internal static bool HasActiveNativeBootstrapFilenameScopeForTest =>
            executingNativePayloadFilename != null;
#endif

        // Diagnostics and status sinks for the host's synchronous native-save
        // stack. The product wires them at startup; the portable boundary
        // suites leave them null and observe no logging, no status text and
        // no behaviour change.
        internal static Func<bool> LoadProgressEnabled;
        internal static Action<string> LoadProgressLog;
        internal static Action<string> ReportLoadPhase;
        internal static Action<string> ReportLoadFenceCounters;

        /// <summary>Wires the sinks above. Only the product calls this, at startup.</summary>
        internal static void InitializeLoadProgress(Func<bool> enabled,
            Action<string> log, Action<string> phase, Action<string> fenceCounters)
        {
            LoadProgressEnabled = enabled;
            LoadProgressLog = log;
            ReportLoadPhase = phase;
            ReportLoadFenceCounters = fenceCounters;
        }

        private static bool IsLoadProgressOn()
        {
            try
            {
                return LoadProgressLog != null &&
                    LoadProgressEnabled?.Invoke() == true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Dumps the fence evaluation counters at a named point of the
        /// native-save stack. A diagnostics fault never reaches the stack.
        /// </summary>
        internal static void ReportLoadFenceCountersAt(string point)
        {
            try { ReportLoadFenceCounters?.Invoke(point); }
            catch (Exception) { }
        }

        /// <summary>
        /// Reports the host's current loading phase: the host's status text
        /// and the lobby entry the clients poll. A phase never reaches the
        /// lobby more often than once per second. A status fault never
        /// reaches the native-save stack.
        /// </summary>
        internal static void ReportLoadPhaseAt(string phase)
        {
            if (phase == null) return;
            try { ReportLoadPhase?.Invoke(phase); }
            catch (Exception) { }
        }

        /// <summary>
        /// One diagnostics log line through the load progress sink. It reads
        /// no clock and builds no string while diagnostics are off or no sink
        /// is wired.
        /// </summary>
        internal static void NoteLoadProgress(string message)
        {
            if (!IsLoadProgressOn()) return;
            try { LoadProgressLog?.Invoke(message); }
            catch (Exception) { }
        }

        /// <summary>
        /// Times one named step of the synchronous native-save stack and logs
        /// its milliseconds and GC collection deltas when the step ends. Each
        /// step also names the loading phase it belongs to.
        /// <see cref="Start"/> returns one shared silent timer, which
        /// allocates and reads nothing while diagnostics are off or no sink is
        /// wired; the phase is reported either way.
        /// </summary>
        internal sealed class NativeSaveStepTimer : IDisposable
        {
            private static readonly NativeSaveStepTimer Silent =
                new NativeSaveStepTimer(null);

            private string step;
            private long started;
            private int collections0;
            private int collections1;
            private int collections2;

            private NativeSaveStepTimer(string name)
            {
                Begin(name);
            }

            /// <summary>
            /// A running timer for <paramref name="name"/>, which begins the
            /// loading phase <paramref name="phase"/>, or the silent one.
            /// </summary>
            internal static NativeSaveStepTimer Start(string name, string phase)
            {
                ReportLoadPhaseAt(phase);
                if (!IsLoadProgressOn()) return Silent;
                return new NativeSaveStepTimer(name);
            }

            /// <summary>
            /// Ends the current step, logging it, reports the loading phase
            /// <paramref name="phase"/> and starts the next step. The silent
            /// timer only reports the phase.
            /// </summary>
            internal void Restart(string name, string phase)
            {
                ReportLoadPhaseAt(phase);
                if (ReferenceEquals(this, Silent)) return;
                Dispose();
                Begin(name);
            }

            private void Begin(string name)
            {
                step = name;
                started = System.Diagnostics.Stopwatch.GetTimestamp();
                collections0 = GC.CollectionCount(0);
                collections1 = GC.CollectionCount(1);
                collections2 = GC.CollectionCount(2);
            }

            public void Dispose()
            {
                if (step == null) return;
                string finished = step;
                step = null;
                long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - started;
                NoteLoadProgress("native save step '" + finished + "': " +
                    elapsed * 1000L / System.Diagnostics.Stopwatch.Frequency + "ms" +
                    " gc0=+" + (GC.CollectionCount(0) - collections0) +
                    " gc1=+" + (GC.CollectionCount(1) - collections1) +
                    " gc2=+" + (GC.CollectionCount(2) - collections2));
            }
        }

        /// <summary>
        /// One-shot custody for the real multiplayer filename prefix while
        /// the retained delayed allocator is selecting its new slot name.
        /// The scope is minted only from the exact delayed native callback;
        /// it is not a general filename or multiplayer authority token.
        /// </summary>
        internal sealed class NativePayloadFilenameCallScope : IDisposable
        {
            internal readonly NativePayloadOwner owner;
            private int completed;
            private int disposed;

            internal NativePayloadFilenameCallScope(NativePayloadOwner owned) =>
                owner = owned;

            internal string ExpectedFolder => owner?.ExpectedSaveFolder;

            internal void RequireCurrent(string returnedFolder, string boundary)
            {
                if (Volatile.Read(ref disposed) != 0 || owner == null ||
                    !owner.IsFilenameSelectionScopeCurrent(this, returnedFolder))
                    owner?.Abort("the exact native filename owner changed across " +
                        (boundary ?? "a filename callback"));
            }

            internal void Complete(string filename)
            {
                if (Interlocked.CompareExchange(ref completed, 1, 0) != 0 ||
                    owner == null || !owner.CompleteFilenameSelection(this, filename))
                    owner?.Abort("the exact native filename selection could not be completed once");
            }

            internal void Abort(string reason) =>
                owner?.Abort(reason ?? "the exact native filename selection was refused");

            internal bool IsCompleted => Volatile.Read(ref completed) == 1;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref disposed, 1) != 0) return;
                if (!IsCompleted)
                    owner?.Refuse("the exact native filename callback returned without completing its selected basename");
                if (ReferenceEquals(executingNativePayloadFilename, this))
                    executingNativePayloadFilename = null;
            }
        }

        internal sealed class NativePayloadSaveCallScope
        {
            private readonly NativePayloadOwner owner;
            private readonly NativePayloadOwner previous;
            private int postfixObserved;
            private int finalized;

            internal NativePayloadSaveCallScope(NativePayloadOwner owned,
                NativePayloadOwner previousOwner)
            {
                owner = owned;
                previous = previousOwner;
            }

            internal void Complete()
            {
                if (Interlocked.Exchange(ref postfixObserved, 1) == 0)
                    owner?.SaveGameBodyReturned(null);
            }

            internal Exception Finalize(Exception exception)
            {
                if (Interlocked.Exchange(ref finalized, 1) == 0)
                {
                    if (exception != null || Volatile.Read(ref postfixObserved) == 0)
                        owner?.SaveGameBodyReturned(exception ??
                            new InvalidOperationException("SaveGame postfix was skipped."));
                }
                if (ReferenceEquals(executingNativePayloadSave, owner))
                    executingNativePayloadSave = previous;
                return exception;
            }
        }

        internal sealed class NativePayloadDelayCallScope
        {
            private readonly NativePayloadOwner owner;
            private int postfixObserved;
            private int finalized;

            internal NativePayloadDelayCallScope(NativePayloadOwner owned) =>
                owner = owned;

            internal void Complete()
            {
                if (Interlocked.Exchange(ref postfixObserved, 1) == 0)
                    owner?.DelayScheduleReturned(null);
            }

            internal Exception Finalize(Exception exception)
            {
                if (Interlocked.Exchange(ref finalized, 1) == 0 &&
                    (exception != null || Volatile.Read(ref postfixObserved) == 0))
                    owner?.DelayScheduleReturned(exception ??
                        new InvalidOperationException("DelayByOneFrame postfix was skipped."));
                return exception;
            }
        }

        internal static bool TryResolveNativePayloadShapes(out string error)
        {
            NativeCampaignBootstrapIngress.NativePayloadShapes cachedShapes;
            NativePayloadShapesAdmissionSnapshot cachedSnapshot;
            lock (NativePayloadShapesCacheGate)
            {
                cachedShapes = nativePayloadShapes;
                cachedSnapshot = nativePayloadShapesAdmissionSnapshot;
            }
            if (cachedShapes != null && cachedSnapshot != null &&
                cachedSnapshot.Matches(cachedShapes) &&
                IsNativePayloadConstructionImageContentCurrent(cachedShapes,
                    out _))
            {
                lock (NativePayloadShapesCacheGate)
                {
                    if (ReferenceEquals(nativePayloadShapes, cachedShapes) &&
                        ReferenceEquals(nativePayloadShapesAdmissionSnapshot,
                            cachedSnapshot) && cachedSnapshot.Matches(cachedShapes))
                    {
                        error = string.Empty;
                        return true;
                    }
                }
            }

            lock (NativePayloadShapesCacheGate)
            {
                if (ReferenceEquals(nativePayloadShapes, cachedShapes) &&
                    ReferenceEquals(nativePayloadShapesAdmissionSnapshot,
                        cachedSnapshot) && nativePayloadShapes != null)
                {
                    nativePayloadShapes = null;
                    nativePayloadShapesAdmissionSnapshot = null;
                    nativePayloadShapesCacheGeneration = unchecked(
                        nativePayloadShapesCacheGeneration + 1L);
                }
            }

#if NATIVE_BOOTSTRAP_BOUNDARY_TEST
            Interlocked.Increment(ref nativePayloadShapeFullInspectionCountForTest);
#endif
            NativeCampaignBootstrapIngress.NativePayloadShapes resolved;
            NativePayloadShapesAdmissionSnapshot admissionSnapshot;
            if (!NativeCampaignBootstrapIngress.TryResolveNativePayloadShapes(
                    out resolved, out error))
            {
                error = "legacy payload-shape ingress resolution failed" +
                    (string.IsNullOrEmpty(error)
                        ? " without a lower-level cause"
                        : ": " + error);
            }
            else if (!NativePayloadShapesAdmissionSnapshot.TryCreate(resolved,
                    out admissionSnapshot, out error))
            {
                error = "legacy payload-shape snapshot capture failed" +
                    (string.IsNullOrEmpty(error)
                        ? " without a lower-level cause"
                        : ": " + error);
            }
            else if (!admissionSnapshot.Matches(resolved))
            {
                error = "legacy payload-shape snapshot no longer matches the resolved shape";
            }
            else if (!IsNativePayloadConstructionImageContentCurrent(resolved,
                    out error))
            {
                error = "legacy payload construction backing is not current" +
                    (string.IsNullOrEmpty(error)
                        ? " without a lower-level cause"
                        : ": " + error);
            }
            else
            {
                lock (NativePayloadShapesCacheGate)
                {
                    nativePayloadShapes = resolved;
                    nativePayloadShapesAdmissionSnapshot = admissionSnapshot;
                    nativePayloadShapesCacheGeneration = unchecked(
                        nativePayloadShapesCacheGeneration + 1L);
                }
                return true;
            }
            lock (NativePayloadShapesCacheGate)
            {
                if (nativePayloadShapes != null)
                {
                    nativePayloadShapes = null;
                    nativePayloadShapesAdmissionSnapshot = null;
                    nativePayloadShapesCacheGeneration = unchecked(
                        nativePayloadShapesCacheGeneration + 1L);
                }
            }
            if (string.IsNullOrEmpty(error))
                error = "the immutable native payload-shape admission snapshot could not be retained";
            return false;
        }

        private sealed class NativePayloadShapesAdmissionSnapshot
        {
            private sealed class FieldSnapshot
            {
                private readonly FieldInfo field;
                private readonly object value;
                private readonly object[] arrayValues;

                internal FieldSnapshot(FieldInfo source, object sourceValue)
                {
                    field = source;
                    if (sourceValue is Array array)
                    {
                        value = array;
                        arrayValues = new object[array.Length];
                        for (int index = 0; index < array.Length; index++)
                            arrayValues[index] = array.GetValue(index);
                    }
                    else
                    {
                        value = sourceValue;
                    }
                }

                internal bool Matches(object target)
                {
                    object current;
                    try { current = field.GetValue(target); }
                    catch (Exception) { return false; }

                    if (value is Array expectedArray)
                    {
                        if (!ReferenceEquals(expectedArray, current) ||
                            !(current is Array currentArray) ||
                            currentArray.Rank != 1 ||
                            currentArray.Length != arrayValues.Length)
                            return false;
                        for (int index = 0; index < arrayValues.Length; index++)
                        {
                            object expected = arrayValues[index];
                            object actual = currentArray.GetValue(index);
                            if (expected == null || actual == null)
                            {
                                if (!ReferenceEquals(expected, actual)) return false;
                            }
                            else if (expected.GetType().IsValueType)
                            {
                                if (!expected.Equals(actual)) return false;
                            }
                            else if (!ReferenceEquals(expected, actual))
                            {
                                return false;
                            }
                        }
                        return true;
                    }

                    if (value == null || current == null)
                        return ReferenceEquals(value, current);
                    return value.GetType().IsValueType
                        ? value.Equals(current)
                        : ReferenceEquals(value, current);
                }
            }

            private readonly NativeCampaignBootstrapIngress.NativePayloadShapes shapes;
            private readonly FieldSnapshot[] payloadFields;
            private readonly NativeCampaignBootstrapIngress.NativeShapes bootstrap;
            private readonly FieldSnapshot[] bootstrapFields;
            private readonly NativeBootstrapNativeConstructionImageAdmissionReceipt
                imageAdmissionReceipt;

            private NativePayloadShapesAdmissionSnapshot(
                NativeCampaignBootstrapIngress.NativePayloadShapes source,
                FieldSnapshot[] payloadFieldSnapshot,
                FieldSnapshot[] bootstrapFieldSnapshot,
                NativeBootstrapNativeConstructionImageAdmissionReceipt imageReceipt)
            {
                shapes = source;
                payloadFields = payloadFieldSnapshot;
                bootstrap = source.Bootstrap;
                bootstrapFields = bootstrapFieldSnapshot;
                imageAdmissionReceipt = imageReceipt;
            }

            internal bool Matches(
                NativeCampaignBootstrapIngress.NativePayloadShapes candidate)
            {
                if (!ReferenceEquals(shapes, candidate) || candidate == null ||
                    !ReferenceEquals(bootstrap, candidate.Bootstrap) ||
                    !ReferenceEquals(imageAdmissionReceipt,
                        candidate.ConstructionGraph?.ImageAdmissionReceipt) ||
                    !MatchesFields(payloadFields, candidate) ||
                    !MatchesFields(bootstrapFields, candidate.Bootstrap))
                    return false;
                return imageAdmissionReceipt != null;
            }

            private static bool MatchesFields(FieldSnapshot[] snapshots,
                object target)
            {
                if (snapshots == null || target == null) return false;
                for (int index = 0; index < snapshots.Length; index++)
                    if (!snapshots[index].Matches(target)) return false;
                return true;
            }

            private static FieldSnapshot[] CaptureFields(Type type, object target)
            {
                FieldInfo[] fields = type.GetFields(BindingFlags.Instance |
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                Array.Sort(fields, (left, right) => left.MetadataToken.CompareTo(
                    right.MetadataToken));
                var snapshots = new FieldSnapshot[fields.Length];
                for (int index = 0; index < fields.Length; index++)
                    snapshots[index] = new FieldSnapshot(fields[index],
                        fields[index].GetValue(target));
                return snapshots;
            }

            internal static bool TryCreate(
                NativeCampaignBootstrapIngress.NativePayloadShapes candidate,
                out NativePayloadShapesAdmissionSnapshot snapshot,
                out string error)
            {
                snapshot = null;
                error = "the native payload-shape snapshot has no exact construction image receipt";
                try
                {
                    NativeBootstrapNativeConstructionImageAdmissionReceipt receipt =
                        candidate?.ConstructionGraph?.ImageAdmissionReceipt;
                    if (candidate == null || candidate.Bootstrap == null ||
                        receipt == null)
                        return false;
                    snapshot = new NativePayloadShapesAdmissionSnapshot(candidate,
                        CaptureFields(candidate.GetType(), candidate),
                        CaptureFields(candidate.Bootstrap.GetType(), candidate.Bootstrap),
                        receipt);
                    if (!snapshot.Matches(candidate))
                    {
                        snapshot = null;
                        error = "the native payload-shape fields changed while the admission snapshot was created";
                        return false;
                    }
                    error = string.Empty;
                    return true;
                }
                catch (Exception exception)
                {
                    snapshot = null;
                    error = "the native payload-shape snapshot could not be retained: " +
                        exception.GetType().Name;
                    return false;
                }
            }
        }

        private static bool IsNativePayloadConstructionImageContentCurrent(
            NativeCampaignBootstrapIngress.NativePayloadShapes shapes,
            out string error)
        {
            NativeBootstrapNativeConstructionImageAdmissionReceipt receipt =
                shapes?.ConstructionGraph?.ImageAdmissionReceipt;
            if (receipt != null) return receipt.IsBackingContentCurrent(out error);
            error = "the immutable native construction image admission receipt is unavailable";
            return false;
        }

        private static bool IsNativePayloadBackingContentCurrent(
            NativeBootstrapEncodeShapeAdmission.NativeBootstrapEncodeShapeEvidence evidence,
            long generation, out string error)
        {
            NativeCampaignBootstrapIngress.NativePayloadShapes shapes;
            NativePayloadShapesAdmissionSnapshot snapshot;
            lock (NativePayloadShapesCacheGate)
            {
                shapes = nativePayloadShapes;
                snapshot = nativePayloadShapesAdmissionSnapshot;
                if (nativePayloadShapesCacheGeneration != generation || shapes == null ||
                    snapshot == null || !ReferenceEquals(shapes.EncodeShapeEvidence, evidence) ||
                    !snapshot.Matches(shapes))
                {
                    error = "the retained native payload-shape or encode evidence changed before its backing-content check";
                    return false;
                }
            }
            NativeBootstrapNativeConstructionImageAdmissionReceipt receipt =
                shapes.ConstructionGraph?.ImageAdmissionReceipt;
            if (receipt == null)
            {
                error = "the retained native construction image receipt is unavailable";
                return false;
            }
            if (!receipt.IsBackingContentCurrent(out error)) return false;
            lock (NativePayloadShapesCacheGate)
            {
                if (nativePayloadShapesCacheGeneration != generation ||
                    !ReferenceEquals(nativePayloadShapes, shapes) ||
                    !ReferenceEquals(nativePayloadShapesAdmissionSnapshot, snapshot) ||
                    !ReferenceEquals(shapes.EncodeShapeEvidence, evidence) ||
                    !snapshot.Matches(shapes))
                {
                    error = "the retained native payload shape changed during its backing-content check";
                    return false;
                }
            }
            error = string.Empty;
            return true;
        }

        internal static bool IsCachedNativePayloadConstructionImageCurrent(
            out string error)
        {
            NativeCampaignBootstrapIngress.NativePayloadShapes shapes;
            NativeBootstrapEncodeShapeAdmission.NativeBootstrapEncodeShapeEvidence
                evidence;
            long generation;
            lock (NativePayloadShapesCacheGate)
            {
                shapes = nativePayloadShapes;
                evidence = shapes?.EncodeShapeEvidence;
                generation = nativePayloadShapesCacheGeneration;
                if (shapes == null || evidence == null ||
                    nativePayloadShapesAdmissionSnapshot == null ||
                    !nativePayloadShapesAdmissionSnapshot.Matches(shapes))
                {
                    error = "the retained native payload cache has no exact construction-image evidence";
                    return false;
                }
            }

            return IsNativePayloadBackingContentCurrent(evidence, generation,
                out error);
        }

        internal static void StoreNativeBootstrapPlayer(MainGame target,
            WorldGameObject value)
        {
            NativePayloadOwner owner = executingNativePayloadAction;
            if (owner == null)
            {
                target.player = value;
                return;
            }
            owner.ObserveDeferredPlayerClear(target, value);
        }

        internal static void StoreNativeBootstrapIntro(bool value)
        {
            NativePayloadOwner owner = executingNativePayloadAction;
            if (owner == null)
            {
                Intro.need_show_first_intro = value;
                return;
            }
            owner.ObserveDeferredIntroStore(value);
        }

        internal static bool TryBeginNativeBootstrapSave(SaveSlotData slot,
            GameSave save, ref PlatformSpecific.OnSaveCompleteDelegate callback,
            out NativePayloadSaveCallScope state)
        {
            state = null;
            NativePayloadOwner owner = executingNativePayloadAction;
            if (owner == null)
            {
                Attempt active = CurrentSnapshot();
                if (active != null && active.RefuseUnownedNativeSave(save))
                    return false;
                return true;
            }

            if (!owner.TryBeginSaveGame(slot, save, callback,
                    out PlatformSpecific.OnSaveCompleteDelegate heldCallback,
                    out string error))
            {
                owner.Refuse(error);
                return false;
            }

            NativePayloadOwner previous = executingNativePayloadSave;
            executingNativePayloadSave = owner;
            callback = heldCallback;
            state = new NativePayloadSaveCallScope(owner, previous);
            return true;
        }

        internal static bool IsExactNativeBootstrapPayloadSave(GameSave save)
        {
            NativePayloadOwner owner = executingNativePayloadSave;
            return owner != null && owner.IsExactSaveGameBoundary(save);
        }

        internal static bool TryWrapNativeBootstrapDelay(ref Action action,
            out NativePayloadDelayCallScope state)
        {
            state = null;
            NativePayloadOwner owner = executingNativePayloadSave;
            if (owner == null) return true;
            if (!owner.TryWrapDelay(action, out Action wrapped, out string error))
            {
                owner.Refuse(error);
                return false;
            }
            if (!NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes ||
                !owner.IsPatchGraphCurrent(out _) ||
                !owner.IsPassiveCurrentForNextNativeEffect)
            {
                owner.Refuse("the exact callback graph, read scopes, or owner changed before DelayByOneFrame entered its native body");
                return false;
            }
            action = wrapped;
            state = new NativePayloadDelayCallScope(owner);
            return true;
        }

        internal static GJTimer ScheduleNativeBootstrapDelay(float seconds,
            GJTimer.VoidDelegate originalCallback)
        {
            NativePayloadOwner owner = executingNativePayloadSave;
            if (owner == null) return GJTimer.AddTimer(seconds, originalCallback);

            if (!owner.TryBeginDelayTimerSchedule(seconds, originalCallback,
                    out NativePayloadOwner.DelayTimerRecord record,
                    out string error))
            {
                owner.Refuse(error);
                throw new NativePayloadOwner.NativePayloadAbortException();
            }

            if (!NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes)
            {
                owner.Refuse("the native delay timer overlapped an active native-read callback scope");
                throw new NativePayloadOwner.NativePayloadAbortException();
            }
            if (!owner.IsPatchGraphCurrent(out _) ||
                !owner.IsPassiveCurrentForNextNativeEffect)
            {
                owner.Refuse("the exact callback graph or owner changed before the native delay timer was queued");
                throw new NativePayloadOwner.NativePayloadAbortException();
            }

            try
            {
                GJTimer timer = GJTimer.AddTimer(seconds, record.WrappedCallback);
                if (!owner.DelayTimerScheduleReturned(record, timer))
                {
                    owner.Refuse("the exact native one-frame timer callback was not retained after AddTimer returned");
                    throw new NativePayloadOwner.NativePayloadAbortException();
                }
                return timer;
            }
            catch (NativePayloadOwner.NativePayloadAbortException)
            {
                throw;
            }
            catch (Exception exception)
            {
                owner.Refuse("the exact native one-frame timer scheduler threw: " +
                    exception.GetType().Name);
                throw;
            }
        }

        internal static void LogNativeBootstrapBoundary(object message)
        {
            NativePayloadOwner owner = executingNativePayloadDelay ??
                executingNativePayloadSave ?? executingNativePayloadAction;
            owner?.BeforeNativeLogBoundary(message);
            UnityEngine.Debug.Log(message);
            owner?.FenceAfterNativeCallback("native initial-save log");
        }

        internal static void RecordNativeBootstrapSlotFilename(string filename)
        {
            NativePayloadOwner owner = executingNativePayloadDelay;
            owner?.RecordFilenameAfterNativeCallback(filename);
        }

        /// <summary>
        /// Claims the exact one-shot filename prefix only while the owned
        /// delayed allocator is executing. With no bootstrap callback active,
        /// the ordinary multiplayer/offline prefix path remains unchanged.
        /// </summary>
        internal static bool TryBeginNativeBootstrapFilenameSelection(
            out NativePayloadFilenameCallScope scope)
        {
            scope = null;
            NativePayloadOwner owner = executingNativePayloadDelay ??
                executingNativePayloadSave ?? executingNativePayloadAction;
            if (owner == null) return false;
            if (!ReferenceEquals(executingNativePayloadDelay, owner) ||
                !owner.TryBeginFilenameSelection(out scope))
                owner.Abort("the native filename prefix ran outside its exact delayed allocator phase");
            return true;
        }

        /// <summary>
        /// Returns false only when the exact delayed new-game action has been
        /// diverted before SaveSlotInfoAndData enters its native writer body.
        /// </summary>
        internal static bool AllowNativeSlotInfoWriter(SaveSlotData slot,
            GameSave save, PlatformSpecific.OnSaveCompleteDelegate callback)
        {
            NativePayloadOwner owner = executingNativePayloadDelay;
            if (owner != null)
            {
                owner.Refuse("the owned allocator reached the writer method instead of its pre-entry callsite gate");
                return false;
            }

            Attempt active = CurrentSnapshot();
            if (active != null && active.RefuseUnownedNativeSave(save))
                return false;
            return true;
        }

        /// <summary>
        /// Called in place of the exact delayed-action callsite. Returning
        /// true consumes the call before the native writer method is entered;
        /// false preserves the original native call instruction.
        /// </summary>
        internal static bool ConsumeNativeBootstrapSlotWriterCallsite(
            SaveSlotData slot, GameSave save,
            PlatformSpecific.OnSaveCompleteDelegate callback)
        {
            NativePayloadOwner owner = executingNativePayloadDelay;
            if (owner != null)
            {
                using (NativeSaveStepTimer.Start("slot metadata capture total", "Saving The World"))
                {
                    owner.CaptureActualSlotMetadata(slot, save, callback);
                }
                return true;
            }

            Attempt active = CurrentSnapshot();
            if (active != null && active.RefuseUnownedNativeSave(save))
                return true;
            return false;
        }

        private static bool TryGetNativePayloadShapes(
            out NativeCampaignBootstrapIngress.NativePayloadShapes shapes,
            out string error)
        {
            return TryGetNativePayloadShapesSnapshot(out shapes, out _, out error);
        }

        internal static bool TryGetNativePayloadShapesSnapshot(
            out NativeCampaignBootstrapIngress.NativePayloadShapes shapes,
            out long generation, out string error)
        {
            if (!TryResolveNativePayloadShapes(out error))
            {
                shapes = null;
                generation = 0L;
                return false;
            }
            lock (NativePayloadShapesCacheGate)
            {
                shapes = nativePayloadShapes;
                generation = nativePayloadShapesCacheGeneration;
                return shapes != null && nativePayloadShapesAdmissionSnapshot != null &&
                    nativePayloadShapesAdmissionSnapshot.Matches(shapes);
            }
        }

        private static bool IsNativePayloadEncodeEvidenceCurrent(
            NativeBootstrapEncodeShapeAdmission.NativeBootstrapEncodeShapeEvidence evidence,
            long generation)
        {
            if (evidence == null) return false;
            NativeCampaignBootstrapIngress.NativePayloadShapes shapes;
            NativePayloadShapesAdmissionSnapshot snapshot;
            lock (NativePayloadShapesCacheGate)
            {
                shapes = nativePayloadShapes;
                snapshot = nativePayloadShapesAdmissionSnapshot;
                if (nativePayloadShapesCacheGeneration != generation ||
                    shapes == null || snapshot == null ||
                    !ReferenceEquals(shapes.EncodeShapeEvidence, evidence) ||
                    !snapshot.Matches(shapes)) return false;
            }
            return IsNativePayloadBackingContentCurrent(evidence, generation,
                out _);
        }

        private static bool IsNativePayloadEncodeEvidenceCurrent(
            NativeBootstrapEncodeShapeAdmission.NativeBootstrapEncodeShapeEvidence evidence,
            long generation,
            NativeCampaignBootstrapIngress.NativePayloadShapes shapes)
        {
            if (evidence == null || shapes == null) return false;
            NativePayloadShapesAdmissionSnapshot snapshot;
            lock (NativePayloadShapesCacheGate)
            {
                snapshot = nativePayloadShapesAdmissionSnapshot;
                if (nativePayloadShapesCacheGeneration != generation ||
                    !ReferenceEquals(nativePayloadShapes, shapes) ||
                    !ReferenceEquals(shapes.EncodeShapeEvidence, evidence) ||
                    snapshot == null || !snapshot.Matches(shapes)) return false;
            }
            return IsNativePayloadBackingContentCurrent(evidence, generation,
                out _);
        }

        private static void RunNativePayloadAction(NativePayloadOwner owner,
            Action nativeAction)
        {
            NativePayloadOwner previous = executingNativePayloadAction;
            if (!owner.BeginAction())
            {
                owner.Refuse("the original native payload Action could not be entered exactly once");
                return;
            }
            executingNativePayloadAction = owner;
            try
            {
                if (!owner.IsCurrent(false))
                {
                    owner.Refuse("the exact native payload action lost its Attempt before invocation");
                    return;
                }
                InvokeRetainedNativeAction(nativeAction);
                owner.ActionReturned();
            }
            catch (NativePayloadOwner.NativePayloadAbortException)
            {
                // The callback fence retired this owner and stopped the
                // original native fragment before its next effect.
            }
            catch
            {
                owner.Refuse("the retained native initial-save Action threw before its writer boundary");
                throw;
            }
            finally
            {
                if (ReferenceEquals(executingNativePayloadAction, owner))
                    executingNativePayloadAction = previous;
            }
        }

        internal sealed class NativePayloadOwner
        {
            internal const int NativeSaveDiagnosticPhaseMetadataAdmission = 1;
            internal const int NativeSaveDiagnosticPhaseSlotToJson = 2;
            internal const int NativeSaveDiagnosticPhaseMapScopeAdmission = 3;
            internal const int NativeSaveDiagnosticPhaseWgoPreflight = 4;
            internal const int NativeSaveDiagnosticPhaseSaveSceneToMeGuard = 5;
            internal const int NativeSaveDiagnosticPhaseFromWgoGuard = 6;
            internal const int NativeSaveDiagnosticPhaseCandidatePublication = 7;
            internal const int NativeSaveDiagnosticPhasePrivateMapSnapshot = 8;
            internal const int NativeSaveDiagnosticPhaseRootSnapshot = 9;
            internal const int NativeSaveDiagnosticPhasePrivateSerializerProbe = 10;
            internal const int NativeSaveDiagnosticPhaseFrameEncoding = 11;
            internal const int NativeSaveDiagnosticPhaseCapturedStoreHandoff = 12;

            internal sealed class NativePayloadAbortException : Exception
            {
                internal NativePayloadAbortException() : base(
                    "The exact native bootstrap payload owner was refused at a callback fence.") { }
            }

            internal sealed class DelayTimerRecord
            {
                private readonly NativePayloadOwner owner;
                private readonly MethodInfo originalMethod;
                private readonly object originalTarget;
                private readonly int threadId;
                private GJTimer queuedTimer;
                private int scheduleReturned;
                private int callbackStarted;
                private int callbackCompleted;
                private readonly GJTimer.VoidDelegate wrappedCallback;

                internal DelayTimerRecord(NativePayloadOwner owned,
                    GJTimer.VoidDelegate callback)
                {
                    owner = owned ?? throw new ArgumentNullException(nameof(owned));
                    OriginalCallback = callback ?? throw new ArgumentNullException(
                        nameof(callback));
                    originalMethod = callback.Method;
                    originalTarget = callback.Target;
                    threadId = Thread.CurrentThread.ManagedThreadId;
                    wrappedCallback = Invoke;
                }

                internal GJTimer.VoidDelegate OriginalCallback { get; }
                internal GJTimer.VoidDelegate WrappedCallback => wrappedCallback;

                internal bool IsOriginalIdentityCurrent =>
                    OriginalCallback.GetInvocationList().Length == 1 &&
                    OriginalCallback.Method.Equals(originalMethod) &&
                    ReferenceEquals(OriginalCallback.Target, originalTarget) &&
                    threadId == owner.threadId;

                internal bool ScheduleReturned =>
                    Volatile.Read(ref scheduleReturned) == 1;
                internal bool CallbackStarted =>
                    Volatile.Read(ref callbackStarted) == 1;
                internal bool CallbackCompleted =>
                    Volatile.Read(ref callbackCompleted) == 1;

                internal bool MarkScheduleReturned(GJTimer timer)
                {
                    if (timer == null || CallbackStarted || !IsOriginalIdentityCurrent ||
                        Volatile.Read(ref scheduleReturned) != 0)
                        return false;
                    queuedTimer = timer;
                    return ReferenceEquals(queuedTimer, timer) &&
                        Interlocked.CompareExchange(ref scheduleReturned, 1, 0) == 0;
                }

                internal bool TryBeginCallback() =>
                    Thread.CurrentThread.ManagedThreadId == threadId &&
                    ScheduleReturned && IsOriginalIdentityCurrent &&
                    Interlocked.CompareExchange(ref callbackStarted, 1, 0) == 0;

                internal bool MarkCallbackCompleted() =>
                    CallbackStarted &&
                    Interlocked.CompareExchange(ref callbackCompleted, 1, 0) == 0;

                private void Invoke() => owner.InvokeDelayTimerCallback(this);
            }

            private sealed class H1PrivateProbeScope : IDisposable
            {
                private NativePayloadOwner owner;
                private readonly int threadId;

                internal H1PrivateProbeScope(NativePayloadOwner exactOwner,
                    int exactThreadId)
                {
                    owner = exactOwner;
                    threadId = exactThreadId;
                }

                internal bool IsExactFor(NativePayloadOwner candidate) =>
                    ReferenceEquals(Volatile.Read(ref owner), candidate) &&
                    threadId == Thread.CurrentThread.ManagedThreadId;

                public void Dispose()
                {
                    NativePayloadOwner current = Interlocked.Exchange(ref owner, null);
                    current?.EndH1PrivateSerializerProbe(this, threadId);
                }
            }

            private sealed class NativeMapCaptureRuntimeIdentityScope : IDisposable
            {
                private sealed class AssemblyReferenceComparer :
                    IEqualityComparer<Assembly>
                {
                    internal static readonly AssemblyReferenceComparer Instance =
                        new AssemblyReferenceComparer();

                    public bool Equals(Assembly left, Assembly right) =>
                        ReferenceEquals(left, right);

                    public int GetHashCode(Assembly assembly) => assembly == null
                        ? 0
                        : System.Runtime.CompilerServices.RuntimeHelpers
                            .GetHashCode(assembly);
                }

                private NativePayloadOwner owner;
                private readonly NativeBootstrapH1PayloadAdmissionReceipt admission;
                private readonly NativeBootstrapInitialNativeInfoCapture metadata;
                private readonly SerializableGameMap map;
                private readonly int threadId;
                private Assembly[] validatedLoadedAssemblies;

                internal NativeMapCaptureRuntimeIdentityScope(
                    NativePayloadOwner exactOwner,
                    NativeBootstrapH1PayloadAdmissionReceipt exactAdmission,
                    NativeBootstrapInitialNativeInfoCapture exactMetadata,
                    SerializableGameMap exactMap, int exactThreadId)
                {
                    owner = exactOwner;
                    admission = exactAdmission;
                    metadata = exactMetadata;
                    map = exactMap;
                    threadId = exactThreadId;
                }

                internal bool IsExactFor(NativePayloadOwner candidate,
                    NativeBootstrapH1PayloadAdmissionReceipt exactAdmission,
                    NativeBootstrapInitialNativeInfoCapture exactMetadata,
                    SerializableGameMap exactMap) =>
                    ReferenceEquals(Volatile.Read(ref owner), candidate) &&
                    ReferenceEquals(admission, exactAdmission) &&
                    ReferenceEquals(metadata, exactMetadata) &&
                    ReferenceEquals(map, exactMap) &&
                    threadId == Thread.CurrentThread.ManagedThreadId;

                internal bool IsLoadedAssemblySetCurrent(Assembly[] observed,
                    out bool sameOrder) => AreSameAssemblyReferenceSet(
                        Volatile.Read(ref validatedLoadedAssemblies), observed,
                        out sameOrder);

                internal bool RememberLoadedAssemblySet(Assembly[] observed)
                {
                    if (observed == null || observed.Any(assembly => assembly == null))
                        return false;
                    Volatile.Write(ref validatedLoadedAssemblies,
                        (Assembly[])observed.Clone());
                    return true;
                }

                private static bool AreSameAssemblyReferenceSet(Assembly[] left,
                    Assembly[] right, out bool sameOrder)
                {
                    sameOrder = false;
                    if (left == null || right == null || left.Length != right.Length)
                        return false;

                    sameOrder = true;
                    for (int index = 0; index < left.Length; index++)
                    {
                        if (ReferenceEquals(left[index], right[index])) continue;
                        sameOrder = false;
                        break;
                    }
                    if (sameOrder) return true;

                    var leftSet = new HashSet<Assembly>(left,
                        AssemblyReferenceComparer.Instance);
                    var rightSet = new HashSet<Assembly>(right,
                        AssemblyReferenceComparer.Instance);
                    return leftSet.Count == left.Length &&
                        rightSet.Count == right.Length && leftSet.SetEquals(rightSet);
                }

                public void Dispose()
                {
                    NativePayloadOwner current = Interlocked.Exchange(ref owner, null);
                    current?.EndNativeMapCaptureRuntimeIdentityScope(this, threadId);
                }
            }

            private readonly Attempt attempt;
            private readonly NativeBootstrapEncodeShapeAdmission.NativeBootstrapEncodeShapeEvidence
                encodeShapeEvidence;
            private readonly long encodeShapeCacheGeneration;
            private readonly Action originalAction;
            private readonly object actionTarget;
            private readonly int threadId;
            private PlatformSpecific.OnSaveCompleteDelegate originalCompletion;
            private readonly PlatformSpecific.OnSaveCompleteDelegate heldCompletion;
            private Action originalDelayedAction;
            private Action wrappedDelayedAction;
            private DelayTimerRecord delayTimerRecord;
            private SaveSlotData allocatorSlot;
            private string generatedFilename;
            private int actionStarted;
            private int actionReturned;
            private int playerClearObserved;
            private int introStoreObserved;
            private int saveGameStarted;
            private int saveGameReturned;
            private int delayScheduled;
            private int delayTimerScheduleStarted;
            private int delayTimerScheduleReturned;
            private int delayScheduleReturned;
            private int delayedActionStarted;
            private int filenameSelectionStarted;
            private int filenameSelectionCompleted;
            private int filenameCallsiteObserved;
            private int metadataCaptureStarted;
            private int mapCaptureStarted;
            private int nativeMapCaptureRuntimeIdentityScopeState;
            private NativeMapCaptureRuntimeIdentityScope
                nativeMapCaptureRuntimeIdentityScope;
            private int metadataCaptured;
            private int nativeSaveDiagnosticPhase;
            private int nativeSaveDiagnosticCompleted;
            private int nativeSaveDiagnosticTotal;
            private int h1PrivateProbeStarted;
            private int h1PrivateProbeState;
            private H1PrivateProbeScope h1PrivateProbeScope;
            private int h1ProbeFixtureAllocationStarted;
            private int h1ProbeFixtureAllocationState;
            private MethodInfo h1ProbeFixtureFactory;
            private int h1ProbeFixtureFactoryThreadId;
            private int refused;
            private int heldCompletionClaimed;
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
            internal string FirstCurrentnessFailureForTest { get; private set; }
            internal string LastCurrentnessFailureForTest { get; private set; }
            internal string H1ReadinessFailureForTest { get; private set; }
            private void NoteCurrentnessFailureForTest(string reason)
            {
                if (FirstCurrentnessFailureForTest == null)
                    FirstCurrentnessFailureForTest = reason;
                LastCurrentnessFailureForTest = reason;
            }
#endif

            internal NativePayloadOwner(Attempt ownedAttempt, Action ownedAction,
                NativeBootstrapEncodeShapeAdmission.NativeBootstrapEncodeShapeEvidence
                    ownedEncodeShapeEvidence, long ownedShapeCacheGeneration,
                int ownedThreadId)
            {
                attempt = ownedAttempt ?? throw new ArgumentNullException(nameof(ownedAttempt));
                originalAction = ownedAction ?? throw new ArgumentNullException(nameof(ownedAction));
                encodeShapeEvidence = ownedEncodeShapeEvidence;
                encodeShapeCacheGeneration = ownedShapeCacheGeneration;
                actionTarget = ownedAction.Target;
                threadId = ownedThreadId;
                heldCompletion = HoldNativeCompletion;
            }

            internal PlatformSpecific.OnSaveCompleteDelegate HeldCompletion =>
                heldCompletion;

            internal Attempt AttemptOwner => attempt;
            internal SaveSlotData NativePayloadSlot => allocatorSlot;
            internal string NativePayloadGeneratedFilename => generatedFilename;

            internal void SetNativeSaveDiagnosticPhase(int phase) =>
                Volatile.Write(ref nativeSaveDiagnosticPhase, phase);

            internal void BeginNativeSaveDiagnosticWork(int phase, int total)
            {
                Volatile.Write(ref nativeSaveDiagnosticPhase, phase);
                Volatile.Write(ref nativeSaveDiagnosticTotal, total);
                Volatile.Write(ref nativeSaveDiagnosticCompleted, 0);
            }

            internal void SetNativeSaveDiagnosticTotal(int total) =>
                Volatile.Write(ref nativeSaveDiagnosticTotal, total);

            internal void ResetNativeSaveDiagnosticCompleted() =>
                Volatile.Write(ref nativeSaveDiagnosticCompleted, 0);

            internal void CompleteNativeSaveDiagnosticWorkItem() =>
                Interlocked.Increment(ref nativeSaveDiagnosticCompleted);

            internal bool HasCurrentEncodeShapeEvidence =>
                attempt.IsNativeBootstrapH1Attempt
                    ? attempt.IsNativeBootstrapH1EncodeShapeCurrent(
                        encodeShapeEvidence, encodeShapeCacheGeneration)
                    : IsNativePayloadEncodeEvidenceCurrent(encodeShapeEvidence,
                        encodeShapeCacheGeneration);

            internal bool IsNativeMapCaptureRuntimeIdentityScopeActive =>
                Volatile.Read(ref nativeMapCaptureRuntimeIdentityScopeState) == 2 &&
                threadId == Thread.CurrentThread.ManagedThreadId &&
                ReferenceEquals(executingNativePayloadDelay, this);

            internal bool IsExactNativeMapCaptureRuntimeIdentityScope(
                SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture metadata,
                NativeBootstrapH1PayloadAdmissionReceipt admission)
            {
                NativeMapCaptureRuntimeIdentityScope scope = Volatile.Read(
                    ref nativeMapCaptureRuntimeIdentityScope);
                return Volatile.Read(ref refused) == 0 &&
                    Volatile.Read(ref mapCaptureStarted) == 1 &&
                    Volatile.Read(ref metadataCaptureStarted) == 1 &&
                    Volatile.Read(ref metadataCaptured) == 0 &&
                    IsNativeMapCaptureRuntimeIdentityScopeActive &&
                    scope != null && scope.IsExactFor(this, admission, metadata, map);
            }

            internal bool TryObserveNativeMapCaptureAssemblySet(
                SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture metadata,
                NativeBootstrapH1PayloadAdmissionReceipt admission,
                out Assembly[] loadedAssemblies, out bool alreadyValidated)
            {
                loadedAssemblies = null;
                alreadyValidated = false;
                NativeMapCaptureRuntimeIdentityScope scope = Volatile.Read(
                    ref nativeMapCaptureRuntimeIdentityScope);
                if (scope == null || !IsExactNativeMapCaptureRuntimeIdentityScope(
                        map, metadata, admission))
                    return false;
                try
                {
                    loadedAssemblies = NativeFenceAssemblyObservationScope.Observe();
                }
                catch (Exception)
                {
                    loadedAssemblies = null;
                    return false;
                }
                if (loadedAssemblies == null ||
                    !IsExactNativeMapCaptureRuntimeIdentityScope(map, metadata,
                        admission) || !scope.IsExactFor(this, admission, metadata, map))
                {
                    loadedAssemblies = null;
                    return false;
                }
                alreadyValidated = scope.IsLoadedAssemblySetCurrent(
                    loadedAssemblies, out bool sameOrder);
                if (alreadyValidated && !sameOrder)
                {
                    if (!ReferenceEquals(attempt.NativeH1PayloadAdmission,
                            admission) ||
                        !attempt.IsNativeBootstrapH1AdmissionIdentityCurrentForPassiveFence(
                            admission) ||
                        !attempt.IsNativePayloadOwnerPassiveIdentityCurrent(this,
                            attempt.NativePayloadSave, attempt.NativePayloadInventory,
                            requireEncoderEvidence: false) ||
                        !scope.IsExactFor(this, admission, metadata, map) ||
                        !scope.RememberLoadedAssemblySet(loadedAssemblies) ||
                        !attempt.IsNativeBootstrapH1AdmissionIdentityCurrentForPassiveFence(
                            admission) ||
                        !attempt.IsNativePayloadOwnerPassiveIdentityCurrent(this,
                            attempt.NativePayloadSave, attempt.NativePayloadInventory,
                            requireEncoderEvidence: false) ||
                        !scope.IsExactFor(this, admission, metadata, map))
                        return false;
                }
                return true;
            }

            internal bool RememberNativeMapCaptureAssemblySetIfCurrent(
                SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture metadata,
                NativeBootstrapH1PayloadAdmissionReceipt admission,
                Assembly[] loadedAssemblies)
            {
                NativeMapCaptureRuntimeIdentityScope scope = Volatile.Read(
                    ref nativeMapCaptureRuntimeIdentityScope);
                if (scope == null || loadedAssemblies == null ||
                    !IsExactNativeMapCaptureRuntimeIdentityScope(map, metadata,
                        admission) ||
                    !ReferenceEquals(attempt.NativeH1PayloadAdmission, admission) ||
                    !attempt.IsNativeBootstrapH1AdmissionIdentityCurrentForPassiveFence(
                        admission) ||
                    !attempt.IsNativePayloadOwnerPassiveIdentityCurrent(this,
                        attempt.NativePayloadSave, attempt.NativePayloadInventory,
                        requireEncoderEvidence: false) ||
                    !NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes ||
                    !scope.IsExactFor(this, admission, metadata, map) ||
                    Volatile.Read(ref refused) != 0)
                    return false;
                return scope.RememberLoadedAssemblySet(loadedAssemblies) &&
                    IsExactNativeMapCaptureRuntimeIdentityScope(map, metadata,
                        admission) &&
                    ReferenceEquals(attempt.NativeH1PayloadAdmission, admission) &&
                    attempt.IsNativeBootstrapH1AdmissionIdentityCurrentForPassiveFence(
                        admission) &&
                    attempt.IsNativePayloadOwnerPassiveIdentityCurrent(this,
                        attempt.NativePayloadSave, attempt.NativePayloadInventory,
                        requireEncoderEvidence: false) &&
                    NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes;
            }

            internal bool IsNativeMapCaptureRuntimeIdentityScopeExactForEnvelope(
                SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture metadata)
            {
                if (!attempt.IsNativeBootstrapH1Attempt) return true;
                NativeBootstrapH1PayloadAdmissionReceipt admission =
                    attempt.NativeH1PayloadAdmission;
                return admission != null &&
                    ReferenceEquals(attempt.NativeH1PayloadAdmission, admission) &&
                    ReferenceEquals(executingNativePayloadDelay, this) &&
                    attempt.IsNativeBootstrapH1MapCaptureEnvelopeIdentityCurrent(
                        this, map, metadata, admission) &&
                    IsExactNativeMapCaptureRuntimeIdentityScope(map, metadata,
                        admission);
            }

            internal bool TryBeginNativeMapCaptureRuntimeIdentityScope(
                SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture metadata,
                out IDisposable scope)
            {
                scope = null;
                if (!attempt.IsNativeBootstrapH1Attempt) return true;
                if (map == null || metadata == null ||
                    ReferenceEquals(map, metadata.Save?.map) ||
                    Volatile.Read(ref mapCaptureStarted) != 1 ||
                    !ReferenceEquals(executingNativePayloadDelay, this) ||
                    threadId != Thread.CurrentThread.ManagedThreadId ||
                    Interlocked.CompareExchange(
                        ref nativeMapCaptureRuntimeIdentityScopeState, 1, 0) != 0)
                {
                    Refuse("the exact native map-capture runtime identity scope was missing, reentered, or bound to another map");
                    return false;
                }

                NativeBootstrapH1PayloadAdmissionReceipt admission =
                    attempt.NativeH1PayloadAdmission;
                if (admission == null ||
                    !ReferenceEquals(admission.EncodeShapeEvidence,
                        encodeShapeEvidence) ||
                    admission.ShapeCacheGeneration != encodeShapeCacheGeneration)
                {
                    Refuse("the exact H1 admission or encoder evidence was missing before runtime identity scope entry");
                    Interlocked.CompareExchange(
                        ref nativeMapCaptureRuntimeIdentityScopeState, 3, 1);
                    return false;
                }
                var selected = new NativeMapCaptureRuntimeIdentityScope(this,
                    admission, metadata, map, threadId);
                Volatile.Write(ref nativeMapCaptureRuntimeIdentityScope, selected);
                try
                {
                    if (!ReferenceEquals(attempt.NativeH1PayloadAdmission,
                            admission) ||
                        !attempt.IsNativePayloadBootstrapMapMetadataCurrent(this,
                            metadata) || !IsCurrent(true) ||
                        !attempt.IsNativeBootstrapH1OwnerActiveCurrent(this,
                            metadata.Save, attempt.NativePayloadInventory) ||
                        !ReferenceEquals(executingNativePayloadDelay, this) ||
                        !selected.IsExactFor(this, admission, metadata, map))
                    {
                        Refuse("the full H1 admission, installed graph, or authenticated native owner changed before map-capture runtime identity scope entry");
                        EndNativeMapCaptureRuntimeIdentityScope(selected, threadId);
                        return false;
                    }
                    if (Interlocked.CompareExchange(
                            ref nativeMapCaptureRuntimeIdentityScopeState, 2, 1) != 1)
                    {
                        Refuse("the exact native map-capture runtime identity scope changed during admission");
                        EndNativeMapCaptureRuntimeIdentityScope(selected, threadId);
                        return false;
                    }
                    Assembly[] loadedAssemblies;
                    string runtimeIdentityError = string.Empty;
                    try
                    {
                        loadedAssemblies = AppDomain.CurrentDomain.GetAssemblies();
                    }
                    catch (Exception exception)
                    {
                        Refuse("the exact loaded assembly set could not be observed while establishing the map-capture scope: " +
                            exception.GetType().FullName);
                        EndNativeMapCaptureRuntimeIdentityScope(selected, threadId);
                        return false;
                    }
                    if (!NativeBootstrapH1SerializerClosureAdmission
                            .IsRuntimeIdentityCurrent(admission.SerializerClosure,
                                loadedAssemblies, out runtimeIdentityError) ||
                        !ReferenceEquals(attempt.NativeH1PayloadAdmission,
                            admission) ||
                        !attempt.IsNativeBootstrapH1AdmissionIdentityCurrentForPassiveFence(
                            admission) ||
                        !attempt.IsNativePayloadOwnerPassiveIdentityCurrent(this,
                            metadata.Save, attempt.NativePayloadInventory,
                            requireEncoderEvidence: false) ||
                        !selected.IsExactFor(this, admission, metadata, map) ||
                        !IsNativeMapCaptureRuntimeIdentityScopeActive ||
                        !selected.RememberLoadedAssemblySet(loadedAssemblies) ||
                        !attempt.IsNativeBootstrapH1AdmissionIdentityCurrentForPassiveFence(
                            admission) ||
                        !attempt.IsNativePayloadOwnerPassiveIdentityCurrent(this,
                            metadata.Save, attempt.NativePayloadInventory,
                            requireEncoderEvidence: false) ||
                        !selected.IsExactFor(this, admission, metadata, map))
                    {
                        Refuse("the exact loaded serializer/runtime assembly identities changed while the map-capture scope was being established" +
                            (string.IsNullOrEmpty(runtimeIdentityError)
                                ? string.Empty
                                : ": " + runtimeIdentityError));
                        EndNativeMapCaptureRuntimeIdentityScope(selected, threadId);
                        return false;
                    }
                    scope = selected;
                    return true;
                }
                catch
                {
                    EndNativeMapCaptureRuntimeIdentityScope(selected, threadId);
                    throw;
                }
            }

            private void EndNativeMapCaptureRuntimeIdentityScope(
                NativeMapCaptureRuntimeIdentityScope scope, int scopeThreadId)
            {
                if (scopeThreadId != Thread.CurrentThread.ManagedThreadId ||
                    !ReferenceEquals(Interlocked.CompareExchange(
                        ref nativeMapCaptureRuntimeIdentityScope, null, scope), scope))
                {
                    Refuse("the native map-capture runtime identity scope was disposed on another thread or replaced");
                    return;
                }
                Interlocked.CompareExchange(
                    ref nativeMapCaptureRuntimeIdentityScopeState, 3, 2);
                Interlocked.CompareExchange(
                    ref nativeMapCaptureRuntimeIdentityScopeState, 3, 1);
            }

            internal bool IsBoundToNativeBootstrapH1Admission(
                Attempt expectedAttempt,
                NativeBootstrapH1PayloadAdmissionReceipt admission) =>
                ReferenceEquals(attempt, expectedAttempt) && admission != null &&
                ReferenceEquals(attempt.NativeH1PayloadAdmission, admission) &&
                ReferenceEquals(encodeShapeEvidence, admission.EncodeShapeEvidence) &&
                encodeShapeCacheGeneration == admission.ShapeCacheGeneration &&
                ReferenceEquals(admission.Shapes.EncodeShapeEvidence,
                    encodeShapeEvidence);

            internal bool IsPatchGraphCurrent(out string error) =>
                attempt.IsNativeCallbackGraphCurrent(out error);

            private bool TryGetOwnedNativePayloadShapes(
                out NativeCampaignBootstrapIngress.NativePayloadShapes shapes,
                out string error)
            {
                if (attempt.IsNativeBootstrapH1Attempt)
                    return attempt.TryGetNativeBootstrapH1PayloadShapes(
                        out shapes, out _, out error);
                return TryGetNativePayloadShapes(out shapes, out error);
            }

            private bool IsOwnedNativePayloadBackingContentCurrent(out string error)
            {
                if (attempt.IsNativeBootstrapH1Attempt)
                    return attempt.IsNativeBootstrapH1BackingContentCurrent(
                        encodeShapeEvidence, encodeShapeCacheGeneration, out error);
                return IsNativePayloadBackingContentCurrent(encodeShapeEvidence,
                    encodeShapeCacheGeneration, out error);
            }

            /// <summary>
            /// Consumes the one exact detached-root probe stage for this payload
            /// owner. It is available only inside the deferred timer's real
            /// capture callback, on the owner thread, after the native action
            /// and allocation returned and before metadata capture completes.
            /// </summary>
            internal bool TryBeginH1PrivateSerializerProbe(
                out IDisposable scope)
            {
                scope = null;
                if (!attempt.IsNativeBootstrapH1Attempt ||
                    threadId != Thread.CurrentThread.ManagedThreadId ||
                    !ReferenceEquals(executingNativePayloadDelay, this) ||
                    delayTimerRecord == null ||
                    !delayTimerRecord.CallbackStarted ||
                    delayTimerRecord.CallbackCompleted ||
                    Volatile.Read(ref actionReturned) != 1 ||
                    Volatile.Read(ref delayedActionStarted) != 1 ||
                    Volatile.Read(ref metadataCaptureStarted) != 1 ||
                    Volatile.Read(ref metadataCaptured) != 0 ||
                    Volatile.Read(ref refused) != 0 ||
                    Interlocked.CompareExchange(ref h1PrivateProbeStarted, 1, 0) != 0)
                    return false;

                // Mark the operation in progress before the owner check: its
                // external reads can re-enter this code and must not mint a
                // second scope.
                Volatile.Write(ref h1PrivateProbeState, 1);
                if (!attempt.IsNativePayloadOwnerPassiveCurrent(this,
                        attempt.NativePayloadSave, attempt.NativePayloadInventory) ||
                    !ReferenceEquals(executingNativePayloadDelay, this) ||
                    delayTimerRecord == null || !delayTimerRecord.CallbackStarted ||
                    delayTimerRecord.CallbackCompleted ||
                    Volatile.Read(ref metadataCaptureStarted) != 1 ||
                    Volatile.Read(ref metadataCaptured) != 0 ||
                    Volatile.Read(ref refused) != 0)
                {
                    Volatile.Write(ref h1PrivateProbeState, 2);
                    return false;
                }

                var candidate = new H1PrivateProbeScope(this, threadId);
                if (Interlocked.CompareExchange(ref h1PrivateProbeScope,
                        candidate, null) != null)
                {
                    Volatile.Write(ref h1PrivateProbeState, 2);
                    return false;
                }
                scope = candidate;
                return true;
            }

            internal bool IsH1PrivateSerializerProbeCurrent()
            {
                H1PrivateProbeScope scope = Volatile.Read(
                    ref h1PrivateProbeScope);
                return attempt.IsNativeBootstrapH1Attempt &&
                    scope != null && scope.IsExactFor(this) &&
                    Volatile.Read(ref h1PrivateProbeStarted) == 1 &&
                    Volatile.Read(ref h1PrivateProbeState) == 1 &&
                    threadId == Thread.CurrentThread.ManagedThreadId &&
                    ReferenceEquals(executingNativePayloadDelay, this) &&
                    delayTimerRecord != null &&
                    delayTimerRecord.CallbackStarted &&
                    !delayTimerRecord.CallbackCompleted &&
                    Volatile.Read(ref actionReturned) == 1 &&
                    Volatile.Read(ref delayedActionStarted) == 1 &&
                    Volatile.Read(ref metadataCaptureStarted) == 1 &&
                    Volatile.Read(ref metadataCaptured) == 0 &&
                    Volatile.Read(ref refused) == 0;
            }

            internal bool TryArmH1ProbeFixtureAllocation(MethodInfo exactFactory)
            {
                if (exactFactory == null || !exactFactory.IsStatic ||
                    exactFactory.ReturnType != typeof(GameSave) ||
                    !IsH1PrivateSerializerProbeCurrent() ||
                    Interlocked.CompareExchange(ref h1ProbeFixtureAllocationStarted,
                        1, 0) != 0)
                    return false;
                h1ProbeFixtureFactoryThreadId = Thread.CurrentThread.ManagedThreadId;
                Volatile.Write(ref h1ProbeFixtureFactory, exactFactory);
                Volatile.Write(ref h1ProbeFixtureAllocationState, 1);
                if (!IsH1PrivateSerializerProbeCurrent())
                {
                    Volatile.Write(ref h1ProbeFixtureAllocationState, 2);
                    return false;
                }
                return true;
            }

            internal bool TryConsumeH1ProbeFixtureAllocation(MethodInfo caller)
            {
                MethodInfo expected = Volatile.Read(ref h1ProbeFixtureFactory);
                if (caller == null || expected == null ||
                    h1ProbeFixtureFactoryThreadId != Thread.CurrentThread.ManagedThreadId ||
                    !caller.Equals(expected) ||
                    Interlocked.CompareExchange(ref h1ProbeFixtureAllocationState,
                        3, 1) != 1)
                    return false;
                Volatile.Write(ref h1ProbeFixtureFactory, null);
                return true;
            }

            internal bool IsH1ProbeFixtureAllocationCurrent() =>
                IsH1PrivateSerializerProbeCurrent() &&
                Volatile.Read(ref h1ProbeFixtureAllocationStarted) == 1 &&
                Volatile.Read(ref h1ProbeFixtureAllocationState) == 3;

            internal void CompleteH1ProbeFixtureAllocation(bool succeeded)
            {
                if (Volatile.Read(ref h1ProbeFixtureAllocationStarted) != 1 ||
                    Interlocked.CompareExchange(
                        ref h1ProbeFixtureAllocationState, 4, 3) != 3 ||
                    !succeeded)
                    Refuse("the exact private H1 serializer fixture allocation did not complete under its one-shot owner scope");
            }

            private void EndH1PrivateSerializerProbe(
                H1PrivateProbeScope scope, int scopeThreadId)
            {
                if (scopeThreadId != Thread.CurrentThread.ManagedThreadId ||
                    !ReferenceEquals(Interlocked.CompareExchange(
                        ref h1PrivateProbeScope, null, scope), scope))
                {
                    Refuse("the exact private H1 root-probe scope was disposed on another thread or replaced");
                    return;
                }
                Interlocked.CompareExchange(ref h1PrivateProbeState, 2, 1);
            }

            internal bool TryBeginNativeBootstrapMapCapture(
                NativeBootstrapInitialNativeInfoCapture metadata)
            {
                if (metadata == null ||
                    !ReferenceEquals(executingNativePayloadDelay, this) ||
                    Volatile.Read(ref delayedActionStarted) != 1 ||
                    Volatile.Read(ref metadataCaptureStarted) != 1 ||
                    Volatile.Read(ref metadataCaptured) != 0 ||
                    Interlocked.CompareExchange(ref mapCaptureStarted, 1, 0) != 0)
                {
                    Refuse("the actual native map capture was missing its exact one-shot payload owner");
                    return false;
                }

                // Latch before full graph/backing inspection, which can enter
                // runtime reflection and must not admit a nested capture.
                if (
                    !attempt.IsNativePayloadBootstrapMapMetadataCurrent(this,
                        metadata) || !IsCurrent(true) ||
                    !IsCurrentNativeBootstrapMapCaptureCurrent(null, metadata))
                {
                    Refuse("the actual native map capture was not admitted by its exact active payload owner");
                    return false;
                }
                if (!IsOwnedNativePayloadBackingContentCurrent(out _) ||
                    !IsCurrentNativeBootstrapMapCaptureCurrent(null, metadata))
                {
                    Refuse("the admitted native construction backing content or map owner changed before isolated-map allocation");
                    return false;
                }
                return true;
            }

            internal bool IsCurrentForNativeBootstrapMapCapture(
                SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture metadata) =>
                IsCurrentNativeBootstrapMapCaptureCurrent(map, metadata);

            internal bool IsActiveForNativeBootstrapMapCapture(
                SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture metadata)
            {
                if (!IsCurrentNativeBootstrapMapCaptureCurrent(map, metadata))
                    return false;

                // Keep live Steam/callback reads out of the passive map fence.
                // They run only immediately before native effects, with the
                // Attempt's active validator fencing each external read.
                bool activeOwner = attempt.IsNativeBootstrapH1Attempt &&
                    IsNativeMapCaptureRuntimeIdentityScopeActive
                    ? attempt.IsNativeBootstrapH1OwnerActiveCurrentForMapCapture(
                        this, attempt.NativePayloadSave,
                        attempt.NativePayloadInventory, map, metadata,
                        attempt.NativeH1PayloadAdmission)
                    : attempt.IsNativePayloadOwnerActiveCurrent(this,
                        attempt.NativePayloadSave, attempt.NativePayloadInventory);
                if (!activeOwner ||
                    !IsCurrentNativeBootstrapMapCaptureCurrent(map, metadata))
                {
                    Refuse("the authenticated native map owner changed before a native capture effect");
                    return false;
                }
                return true;
            }

            internal bool IsCurrentForNativeBootstrapMapCapturePublication(
                SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture metadata)
            {
                // Publication always runs the full proofs, never a reused one.
                using (NativeBootstrapFenceMemo.Suspend())
                    return IsCurrentForNativeBootstrapMapCapturePublicationCore(map, metadata);
            }

            private bool IsCurrentForNativeBootstrapMapCapturePublicationCore(
                SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture metadata)
            {
                if (attempt.IsNativeBootstrapH1Attempt)
                {
                    NativeBootstrapH1PayloadAdmissionReceipt admission =
                        attempt.NativeH1PayloadAdmission;
                    if (admission == null ||
                        !IsExactNativeMapCaptureRuntimeIdentityScope(map,
                            metadata, admission) ||
                        !IsNativeBootstrapH1PayloadAdmissionCurrent(admission,
                            out _) ||
                        !attempt.IsNativePayloadBootstrapMapMetadataCurrent(this,
                            metadata))
                    {
                        Refuse("the full backing admission, installed callback graph, or native owner changed at initial-map publication");
                        return false;
                    }
                    return true;
                }
                return IsCurrentNativeBootstrapMapCaptureCurrent(map, metadata);
            }

            private bool IsCurrentNativeBootstrapMapCaptureCurrent(
                SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture metadata)
            {
                if (metadata == null)
                {
                    Refuse("the exact native slot metadata disappeared during map capture");
                    return false;
                }
                bool metadataCurrent = attempt.IsNativeBootstrapH1Attempt &&
                    IsNativeMapCaptureRuntimeIdentityScopeActive
                    ? attempt.IsNativePayloadBootstrapMapMetadataRuntimeCurrent(
                        this, map, metadata,
                        attempt.NativeH1PayloadAdmission)
                    : attempt.IsNativePayloadBootstrapMapMetadataCurrent(this,
                        metadata);
                if (Volatile.Read(ref refused) != 0 ||
                    threadId != Thread.CurrentThread.ManagedThreadId ||
                    !ReferenceEquals(executingNativePayloadDelay, this) ||
                    Volatile.Read(ref delayedActionStarted) != 1 ||
                    Volatile.Read(ref metadataCaptureStarted) != 1 ||
                    Volatile.Read(ref mapCaptureStarted) != 1 ||
                    Volatile.Read(ref metadataCaptured) != 0 ||
                    !metadataCurrent ||
                    (map != null && ReferenceEquals(map,
                        attempt.NativePayloadSave?.map)))
                {
                    Refuse("the exact authenticated owner, slot, save, inventory, session, encoder cache, or map graph changed during native map capture");
                    return false;
                }
                return true;
            }

            internal bool BeginAction() =>
                Interlocked.CompareExchange(ref actionStarted, 1, 0) == 0;

            internal bool IsCurrent(bool requireActionReturned)
            {
                bool ownerLocallyCurrent = threadId == Thread.CurrentThread.ManagedThreadId &&
                    Volatile.Read(ref refused) == 0 &&
                    (!requireActionReturned || Volatile.Read(ref actionReturned) == 1);
                if (!ownerLocallyCurrent)
                {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                    NoteCurrentnessFailureForTest("payload owner thread/refusal/action-return state");
#endif
                    return false;
                }
                if (!IsPatchGraphCurrent(out _))
                {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                    NoteCurrentnessFailureForTest("native payload capture graph support");
#endif
                    return false;
                }
                if (!attempt.IsNativePayloadOwnerActiveCurrent(this,
                        attempt.NativePayloadSave, attempt.NativePayloadInventory))
                {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                    NoteCurrentnessFailureForTest("Attempt active native payload owner");
#endif
                    return false;
                }
                return true;
            }

            internal bool IsReadyForH1()
            {
                if (threadId != Thread.CurrentThread.ManagedThreadId ||
                    Volatile.Read(ref refused) != 0 ||
                    Volatile.Read(ref actionReturned) != 1 ||
                    Volatile.Read(ref delayedActionStarted) != 1 ||
                    Volatile.Read(ref metadataCaptured) != 1 ||
                    ReferenceEquals(executingNativePayloadDelay, this) ||
                    attempt.NativePayloadCaptureSnapshot == null ||
                    !ReferenceEquals(attempt.NativePayloadCaptureSnapshot.Metadata,
                        attempt.NativePayloadMetadata))
                {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                    H1ReadinessFailureForTest = "basic readiness state";
#endif
                    return false;
                }
                bool current = IsCurrent(true);
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                H1ReadinessFailureForTest = current ? string.Empty :
                    LastCurrentnessFailureForTest ?? "unclassified currentness failure";
#endif
                return current;
            }

            internal bool IsH1StorageReady =>
                threadId == Thread.CurrentThread.ManagedThreadId &&
                Volatile.Read(ref refused) == 0 &&
                Volatile.Read(ref actionReturned) == 1 &&
                Volatile.Read(ref delayedActionStarted) == 1 &&
                Volatile.Read(ref metadataCaptured) == 1 &&
                !ReferenceEquals(executingNativePayloadDelay, this) &&
                attempt.NativePayloadCaptureSnapshot != null &&
                ReferenceEquals(attempt.NativePayloadCaptureSnapshot.Metadata,
                    attempt.NativePayloadMetadata);

#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
            internal string CurrentH1ReadinessFailureForTest =>
                H1ReadinessFailureForTest;
#endif

            internal bool IsPassiveCurrentForNextNativeEffect =>
                Volatile.Read(ref refused) == 0 &&
                threadId == Thread.CurrentThread.ManagedThreadId &&
                NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes &&
                IsPatchGraphCurrent(out _) &&
                attempt.IsNativePayloadOwnerPassiveCurrent(this,
                    attempt.NativePayloadSave, attempt.NativePayloadInventory);

            internal void ObserveDeferredPlayerClear(MainGame target,
                WorldGameObject value)
            {
                if (!ReferenceEquals(executingNativePayloadAction, this) ||
                    !ReferenceEquals(target, attempt.NativePayloadGame) ||
                    !ReferenceEquals(value, null) || Volatile.Read(ref actionStarted) != 1 ||
                    Interlocked.CompareExchange(ref playerClearObserved, 1, 0) != 0 ||
                    !IsCurrent(false))
                    Abort("the original Action did not make its one exact deferred player-clear observation");
            }

            internal void ObserveDeferredIntroStore(bool value)
            {
                if (!ReferenceEquals(executingNativePayloadAction, this) || !value ||
                    Volatile.Read(ref playerClearObserved) != 1 ||
                    Interlocked.CompareExchange(ref introStoreObserved, 1, 0) != 0 ||
                    !IsCurrent(false))
                    Abort("the original Action did not make its one exact deferred Intro-store observation");
            }

            internal bool TryBeginSaveGame(SaveSlotData slot, GameSave save,
                PlatformSpecific.OnSaveCompleteDelegate callback,
                out PlatformSpecific.OnSaveCompleteDelegate replacement,
                out string error)
            {
                replacement = null;
                error = "the original Action did not reach its exact null-slot SaveGame call";
                if (!ReferenceEquals(executingNativePayloadAction, this) ||
                    slot != null || !ReferenceEquals(save, attempt.NativePayloadSave) ||
                    Volatile.Read(ref actionStarted) != 1 ||
                    Volatile.Read(ref playerClearObserved) != 1 ||
                    Volatile.Read(ref introStoreObserved) != 1 || callback == null ||
                    callback.GetInvocationList().Length != 1 ||
                    originalAction.GetInvocationList().Length != 1 ||
                    !TryGetOwnedNativePayloadShapes(out var shapes, out error) ||
                    !callback.Method.Equals(shapes.Bootstrap.OnSaveComplete) ||
                    callback.Target == null ||
                    callback.Target.GetType() != shapes.Bootstrap.OnSaveComplete.DeclaringType ||
                    !ReferenceEquals(callback.Target, originalAction.Target) ||
                    !ReferenceEquals(shapes.Bootstrap.OnNewGameLoadedDelegate.GetValue(
                        originalAction.Target), attempt.NativePayloadEffectiveLoaded) ||
                    !IsCurrent(false) ||
                    Interlocked.CompareExchange(ref saveGameStarted, 1, 0) != 0)
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the exact original OnSaveComplete delegate or SaveGame arguments changed";
                    return false;
                }
                originalCompletion = callback;
                replacement = heldCompletion;
                return true;
            }

            internal bool IsExactSaveGameBoundary(GameSave save) =>
                threadId == Thread.CurrentThread.ManagedThreadId &&
                ReferenceEquals(executingNativePayloadSave, this) &&
                Volatile.Read(ref refused) == 0 &&
                Volatile.Read(ref saveGameStarted) == 1 &&
                Volatile.Read(ref saveGameReturned) == 0 &&
                ReferenceEquals(save, attempt.NativePayloadSave) &&
                attempt.IsNativePayloadOwnerPassiveCurrent(this, save,
                    attempt.NativePayloadInventory);

            internal bool TryWrapDelay(Action candidate, out Action wrapped,
                out string error)
            {
                wrapped = null;
                error = "SaveGame did not schedule its exact generated delayed Action";
                if (!ReferenceEquals(executingNativePayloadSave, this) ||
                    candidate == null || candidate.GetInvocationList().Length != 1 ||
                    !TryGetOwnedNativePayloadShapes(out var shapes, out error) ||
                    !candidate.Method.Equals(shapes.SaveGameDelayedAction) ||
                    candidate.Target == null ||
                    candidate.Target.GetType() != shapes.SaveGameDelayedAction.DeclaringType ||
                    Interlocked.CompareExchange(ref delayScheduled, 1, 0) != 0 ||
                    !IsExactDelayedActionTarget(candidate.Target, shapes) ||
                    !IsCurrent(false))
                    return false;

                originalDelayedAction = candidate;
                wrapped = InvokeDelayedAction;
                wrappedDelayedAction = wrapped;
                return true;
            }

            internal bool TryBeginDelayTimerSchedule(float seconds,
                GJTimer.VoidDelegate originalCallback,
                out DelayTimerRecord record, out string error)
            {
                record = null;
                error = "the retained DelayByOneFrame callback did not match its exact queued native timer closure";
                if (!ReferenceEquals(executingNativePayloadSave, this) ||
                    Volatile.Read(ref delayScheduled) != 1 ||
                    Volatile.Read(ref delayScheduleReturned) != 0 ||
                    BitConverter.ToInt32(BitConverter.GetBytes(seconds), 0) !=
                        BitConverter.ToInt32(BitConverter.GetBytes(0.001f), 0) ||
                    !TryGetOwnedNativePayloadShapes(out var shapes, out error) ||
                    !IsExactDelayTimerCallback(originalCallback, shapes) ||
                    Volatile.Read(ref delayTimerScheduleStarted) != 0 ||
                    Volatile.Read(ref refused) != 0 || !IsCurrent(false) ||
                    Interlocked.CompareExchange(ref delayTimerScheduleStarted, 1, 0) != 0)
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the native delay timer arguments, callback, or Attempt state changed before scheduling";
                    return false;
                }

                record = new DelayTimerRecord(this, originalCallback);
                delayTimerRecord = record;
                if (!IsCurrent(false) || !ReferenceEquals(delayTimerRecord, record) ||
                    !IsExactDelayTimerCallback(originalCallback, shapes))
                {
                    record = null;
                    error = "the exact outer timer record lost its owner before AddTimer";
                    return false;
                }
                error = string.Empty;
                return true;
            }

            private bool IsExactDelayTimerCallback(
                GJTimer.VoidDelegate callback,
                NativeCampaignBootstrapIngress.NativePayloadShapes shapes)
            {
                if (callback == null || callback.GetInvocationList().Length != 1 ||
                    shapes == null || !callback.Method.Equals(shapes.DelayTimerCallback) ||
                    callback.Target == null ||
                    callback.Target.GetType() != shapes.DelayTimerCallback.DeclaringType ||
                    wrappedDelayedAction == null)
                    return false;
                try
                {
                    return ReferenceEquals(shapes.DelayTimerActionField.GetValue(
                        callback.Target), wrappedDelayedAction);
                }
                catch (Exception) { return false; }
            }

            internal bool DelayTimerScheduleReturned(DelayTimerRecord record,
                GJTimer timer)
            {
                if (!ReferenceEquals(delayTimerRecord, record) || record == null ||
                    timer == null || Volatile.Read(ref refused) != 0 ||
                    Volatile.Read(ref delayTimerScheduleStarted) != 1 ||
                    Volatile.Read(ref delayTimerScheduleReturned) != 0 ||
                    record.CallbackStarted || !record.IsOriginalIdentityCurrent ||
                    !IsCurrent(false) || !record.MarkScheduleReturned(timer) ||
                    !IsCurrent(false) || !ReferenceEquals(delayTimerRecord, record))
                    return false;
                Volatile.Write(ref delayTimerScheduleReturned, 1);
                return true;
            }

            internal bool TryBeginFilenameSelection(
                out NativePayloadFilenameCallScope scope)
            {
                scope = null;
                if (threadId != Thread.CurrentThread.ManagedThreadId ||
                    !ReferenceEquals(executingNativePayloadDelay, this) ||
                    Volatile.Read(ref delayedActionStarted) != 1 ||
                    Volatile.Read(ref actionReturned) != 1 ||
                    originalDelayedAction == null ||
                    Volatile.Read(ref filenameSelectionStarted) != 0 ||
                    Volatile.Read(ref filenameSelectionCompleted) != 0 ||
                    Volatile.Read(ref filenameCallsiteObserved) != 0 ||
                    !attempt.IsNativePayloadOwnerPassiveCurrent(this,
                        attempt.NativePayloadSave, attempt.NativePayloadInventory))
                {
                    Refuse("the exact native filename selection was stale, duplicated, or outside the delayed allocation callback");
                    return false;
                }

                if (Interlocked.CompareExchange(ref filenameSelectionStarted, 1, 0) != 0)
                {
                    Refuse("the exact native filename callback was reentered");
                    return false;
                }

                var candidate = new NativePayloadFilenameCallScope(this);
                if (Interlocked.CompareExchange(ref executingNativePayloadFilename,
                        candidate, null) != null)
                {
                    Refuse("another native filename callback scope was already active");
                    return false;
                }
                scope = candidate;
                return true;
            }

            internal bool IsFilenameSelectionScopeCurrent(
                NativePayloadFilenameCallScope scope, string returnedFolder)
            {
                return threadId == Thread.CurrentThread.ManagedThreadId &&
                    ReferenceEquals(scope, executingNativePayloadFilename) &&
                    ReferenceEquals(executingNativePayloadDelay, this) &&
                    Volatile.Read(ref refused) == 0 &&
                    Volatile.Read(ref filenameSelectionStarted) == 1 &&
                    Volatile.Read(ref filenameSelectionCompleted) == 0 &&
                    !string.IsNullOrWhiteSpace(ExpectedSaveFolder) &&
                    string.Equals(returnedFolder, ExpectedSaveFolder,
                        StringComparison.Ordinal) &&
                    attempt.IsNativePayloadOwnerPassiveCurrent(this,
                        attempt.NativePayloadSave, attempt.NativePayloadInventory);
            }

            internal bool CompleteFilenameSelection(
                NativePayloadFilenameCallScope scope, string filename)
            {
                if (!IsFilenameSelectionScopeCurrent(scope, ExpectedSaveFolder) ||
                    string.IsNullOrWhiteSpace(filename) || filename.Length > 256 ||
                    Interlocked.CompareExchange(ref generatedFilename, filename, null) != null)
                    return false;
                return Interlocked.CompareExchange(ref filenameSelectionCompleted,
                    1, 0) == 0;
            }

            private void InvokeDelayTimerCallback(DelayTimerRecord record)
            {
                // Claim the exact queued record before any callback-capable
                // identity/currentness query. Those queries can reenter this
                // delegate while its outer invocation is still on the stack.
                if (record == null || !ReferenceEquals(delayTimerRecord, record) ||
                    !record.ScheduleReturned ||
                    Volatile.Read(ref delayTimerScheduleReturned) != 1 ||
                    Volatile.Read(ref delayScheduleReturned) != 1 ||
                    Volatile.Read(ref saveGameReturned) != 1 ||
                    Volatile.Read(ref actionReturned) != 1 ||
                    !record.IsOriginalIdentityCurrent ||
                    Thread.CurrentThread.ManagedThreadId != threadId ||
                    (executingNativePayloadDelay != null &&
                     !ReferenceEquals(executingNativePayloadDelay, this)) ||
                    !record.TryBeginCallback())
                {
                    Refuse("the exact one-shot native delay timer became stale, synchronous, or reentrant before its original callback");
                    return;
                }

                NativePayloadOwner previous = executingNativePayloadDelay;
                executingNativePayloadDelay = this;
                try
                {
                    NativeCampaignBootstrapIngress.NativePayloadShapes shapes = null;
                    if (!NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes ||
                        !TryGetOwnedNativePayloadShapes(out shapes, out _) ||
                        !IsCurrent(true) ||
                        !IsExactDelayTimerCallback(record.OriginalCallback, shapes) ||
                        !attempt.IsNativePayloadOwnerPassiveCurrent(this,
                            attempt.NativePayloadSave, attempt.NativePayloadInventory))
                    {
                        Abort("the exact native delay timer changed immediately before its callback");
                        return;
                    }
#if NATIVE_BOOTSTRAP_BOUNDARY_TEST
                    NativeBootstrapRuntimeTestBoundary.DispatchDelayTimerCallback(
                        record.OriginalCallback);
#else
                    record.OriginalCallback();
#endif
                    if (!IsCurrent(true) ||
                        !IsExactDelayTimerCallback(record.OriginalCallback, shapes) ||
                        Volatile.Read(ref metadataCaptured) != 1 ||
                        !record.MarkCallbackCompleted())
                        Abort("the original native delay timer returned without one exact metadata capture");
                }
                catch (NativePayloadAbortException)
                {
                    // Refusal is sticky; do not allow this callback to retry.
                }
                catch
                {
                    Refuse("the retained native delay timer callback threw");
                    throw;
                }
                finally
                {
                    if (executingNativePayloadFilename != null &&
                        ReferenceEquals(executingNativePayloadFilename.owner, this))
                        executingNativePayloadFilename.Dispose();
                    if (ReferenceEquals(executingNativePayloadDelay, this))
                        executingNativePayloadDelay = previous;
                }

                // The wrapped native allocation Action returns before its
                // enclosing one-shot timer callback. H1 must begin only after
                // that outer owner scope has also unwound and the timer record
                // has recorded its unique successful completion.
                if (Volatile.Read(ref refused) != 0) return;
                if (!record.CallbackCompleted || Volatile.Read(ref metadataCaptured) != 1)
                {
                    Refuse("the exact native delay timer did not unwind with one captured initial frame");
                    return;
                }
                if (!IsReadyForH1())
                {
                    Refuse("the exact native delay timer did not unwind into a complete H1 boundary");
                    return;
                }
                if (!attempt.NotifyNativePayloadActionCompleteForH1(this))
                    Refuse("the exact post-unwind H1 publication hook was unavailable or did not commit and reopen H1");
            }

            private bool IsExactDelayedActionTarget(object target,
                NativeCampaignBootstrapIngress.NativePayloadShapes shapes)
            {
                return IsExactDirectCapture(target, shapes, null,
                    attempt.NativePayloadSave, heldCompletion, null);
            }

            private bool IsExactDirectCapture(object target,
                NativeCampaignBootstrapIngress.NativePayloadShapes shapes,
                SaveSlotData expectedSlot, GameSave expectedSave,
                PlatformSpecific.OnSaveCompleteDelegate expectedHeld,
                PlatformSpecific.OnSaveCompleteDelegate expectedCache)
            {
                if (target == null || shapes == null ||
                    shapes.ClosureLayout !=
                        NativeCampaignBootstrapIngress.NativePayloadClosureLayout.DirectCapturedFields ||
                    target.GetType() != shapes.SaveGameDelayedAction.DeclaringType ||
                    target.GetType() != shapes.SaveGameWriterCompletion.DeclaringType ||
                    !Equals(shapes.SaveGameDelayedSlotField,
                        shapes.SaveGameWriterSlotField) ||
                    !Equals(shapes.SaveGameDelayedSaveField,
                        shapes.SaveGameWriterSaveField) ||
                    !Equals(shapes.SaveGameDelayedOriginalCallbackField,
                        shapes.SaveGameWriterOriginalCallbackField) ||
                    Equals(shapes.SaveGameDelayedOriginalCallbackField,
                        shapes.SaveGameDelayedCachedCompletionField))
                    return false;
                try
                {
                    return ReferenceEquals(shapes.SaveGameDelayedSlotField.GetValue(target),
                            expectedSlot) &&
                        ReferenceEquals(shapes.SaveGameDelayedSaveField.GetValue(target),
                            expectedSave) &&
                        ReferenceEquals(shapes.SaveGameDelayedOriginalCallbackField.GetValue(target),
                            expectedHeld) &&
                        ReferenceEquals(shapes.SaveGameDelayedCachedCompletionField.GetValue(target),
                            expectedCache);
                }
                catch (Exception) { return false; }
            }

            internal void DelayScheduleReturned(Exception exception)
            {
                if (exception != null || Volatile.Read(ref delayScheduled) != 1 ||
                    Volatile.Read(ref delayTimerScheduleReturned) != 1 ||
                    delayTimerRecord == null || !delayTimerRecord.ScheduleReturned ||
                    Volatile.Read(ref delayedActionStarted) != 0 || !IsCurrent(false))
                {
                    Refuse("the native one-frame timer could not be retained as an exact deferred allocation boundary");
                    return;
                }
                Volatile.Write(ref delayScheduleReturned, 1);
            }

            internal void SaveGameBodyReturned(Exception exception)
            {
                if (exception != null || Volatile.Read(ref saveGameStarted) != 1 ||
                    Volatile.Read(ref delayScheduled) != 1 ||
                    Volatile.Read(ref delayScheduleReturned) != 1 || !IsCurrent(false))
                {
                    Refuse("the null-slot SaveGame body did not unwind after scheduling its exact timer");
                    return;
                }
                Volatile.Write(ref saveGameReturned, 1);
            }

            internal void ActionReturned()
            {
                bool playerClear = Volatile.Read(ref playerClearObserved) == 1;
                bool introStore = Volatile.Read(ref introStoreObserved) == 1;
                bool saveStarted = Volatile.Read(ref saveGameStarted) == 1;
                bool saveReturned = Volatile.Read(ref saveGameReturned) == 1;
                bool current = playerClear && introStore && saveStarted &&
                    saveReturned && IsCurrent(false);
                if (!current)
                {
                    Refuse("the original native Action did not return after one fully owned null-slot SaveGame call (player-clear=" +
                        playerClear + ", intro-store=" + introStore + ", save-started=" +
                        saveStarted + ", save-returned=" + saveReturned + ", owner-current=" +
                        current + ")");
                    return;
                }
                Volatile.Write(ref actionReturned, 1);
            }

            internal void RecordFilenameAfterNativeCallback(string candidate)
            {
                if (Volatile.Read(ref delayedActionStarted) != 1 ||
                    string.IsNullOrWhiteSpace(candidate) || candidate.Length > 256 ||
                    Volatile.Read(ref filenameSelectionStarted) != 1 ||
                    Volatile.Read(ref filenameSelectionCompleted) != 1 ||
                    Interlocked.CompareExchange(ref filenameCallsiteObserved, 1, 0) != 0 ||
                    !string.Equals(Volatile.Read(ref generatedFilename), candidate,
                        StringComparison.Ordinal) ||
                    !IsCurrent(true) ||
                    !TryGetOwnedNativePayloadShapes(out var shapes, out _) ||
                    !IsExactDirectCapture(originalDelayedAction?.Target, shapes, null,
                        attempt.NativePayloadSave, heldCompletion, null))
                    Abort("the native slot filename producer changed or ran outside its exact delayed Action");
            }

            internal string ExpectedSaveFolder => attempt.NativePayloadSaveFolder;

            internal void BeforeNativeLogBoundary(object message)
            {
                if (!ReferenceEquals(executingNativePayloadDelay, this))
                {
                    if (!IsCurrent(false))
                        Abort("the Attempt changed before the native save log callback");
                    return;
                }

                NativeCampaignBootstrapIngress.NativePayloadShapes shapes;
                if (!IsCurrent(true) ||
                    !TryGetOwnedNativePayloadShapes(out shapes, out _) ||
                    originalDelayedAction == null)
                {
                    Abort("the exact delayed allocator changed before its native log callback");
                    return;
                }

                if (allocatorSlot == null)
                {
                    object observedSlot;
                    try
                    {
                        observedSlot = shapes.SaveGameDelayedSlotField.GetValue(
                            originalDelayedAction.Target);
                    }
                    catch (Exception)
                    {
                        Abort("the exact direct-capture slot field could not be read before logging");
                        return;
                    }
                    SaveSlotData slot = observedSlot as SaveSlotData;
                    if (slot == null)
                    {
                        Abort("the exact delayed closure did not contain a native SaveSlotData allocation");
                        return;
                    }
                    if (ReferenceEquals(slot, attempt.NativePayloadPriorSlot) ||
                        !IsExactDirectCapture(originalDelayedAction.Target, shapes, slot,
                            attempt.NativePayloadSave, heldCompletion, null) ||
                        !ReferenceEquals(shapes.SlotLinkedSaveField.GetValue(slot),
                            attempt.NativePayloadSave) ||
                        !string.Equals(shapes.SlotFilenameField.GetValue(slot) as string,
                            generatedFilename, StringComparison.Ordinal))
                    {
                        Abort("the allocated slot was not the exact generated filename/save stored in the native closure");
                        return;
                    }
                    allocatorSlot = slot;
                }

                if (!IsExactDirectCapture(originalDelayedAction.Target, shapes,
                        allocatorSlot, attempt.NativePayloadSave, heldCompletion, null))
                    Abort("the exact direct-capture fields changed before native logging");
            }

            internal void FenceAfterNativeCallback(string boundary)
            {
                if (!IsCurrent(Volatile.Read(ref actionReturned) == 1))
                    Abort("the Attempt changed across " + boundary + " before the next native effect");
                if (originalDelayedAction != null &&
                    (!TryGetOwnedNativePayloadShapes(out var shapes, out _) ||
                     !IsExactDirectCapture(originalDelayedAction.Target, shapes,
                         allocatorSlot, attempt.NativePayloadSave, heldCompletion, null)))
                    Abort("the exact direct-capture slot/save/held/cache fields changed across " +
                        boundary + " before the next native effect");
            }

            internal void Abort(string reason)
            {
                Refuse(reason);
                throw new NativePayloadAbortException();
            }

            private void InvokeDelayedAction()
            {
                if (!IsCurrent(true) || Volatile.Read(ref saveGameReturned) != 1 ||
                    Volatile.Read(ref delayScheduleReturned) != 1 ||
                    Interlocked.CompareExchange(ref delayedActionStarted, 1, 0) != 0 ||
                    !TryGetOwnedNativePayloadShapes(out var initialShapes, out _) ||
                    !IsExactDirectCapture(originalDelayedAction?.Target, initialShapes,
                        null, attempt.NativePayloadSave, heldCompletion, null))
                {
                    Refuse("the generated native allocation callback ran before SaveGame unwound or ran more than once");
                    return;
                }

                NativePayloadOwner previous = executingNativePayloadDelay;
                executingNativePayloadDelay = this;
                try
                {
                    if (!IsCurrent(true))
                    {
                        Refuse("the exact Attempt changed before the allocator callback");
                        return;
                    }
                    InvokeRetainedNativeAction(originalDelayedAction);
                    if (!IsCurrent(true) || Volatile.Read(ref metadataCaptured) != 1)
                    {
                        Refuse("the exact delayed Action returned without one actual slot metadata capture");
                        return;
                    }
                }
                catch (NativePayloadAbortException)
                {
                    // The callback fence retired this owner and stopped the
                    // original allocator before its next native effect.
                }
                catch
                {
                    Refuse("the retained native delayed allocation Action threw");
                    throw;
                }
                finally
                {
                    if (ReferenceEquals(executingNativePayloadDelay, this))
                        executingNativePayloadDelay = previous;
                }

                // The enclosing timer callback owns executingNativePayloadDelay
                // through this return. Its post-finally tail performs H1 only
                // after the timer record is complete and every TLS scope is gone.
            }

            internal void CaptureActualSlotMetadata(SaveSlotData slot, GameSave save,
                PlatformSpecific.OnSaveCompleteDelegate writerCallback)
            {
                // Timed up to the slot writer: shape evidence, owner fences
                // and the capture lease.
                NativeSaveStepTimer step = NativeSaveStepTimer.Start(
                    "slot metadata admission", "Saving The World");
                SetNativeSaveDiagnosticPhase(
                    NativeSaveDiagnosticPhaseMetadataAdmission);
                string shapeError = string.Empty;
                if (encodeShapeEvidence == null)
                {
                    Refuse("the owned native payload has no inspected encoder-shape evidence");
                    step.Dispose();
                    return;
                }

                bool hasShapes = attempt.IsNativeBootstrapH1Attempt
                    ? attempt.TryGetNativeBootstrapH1PayloadShapes(
                        out var h1Shapes, out long h1Generation, out shapeError)
                    : TryGetNativePayloadShapesSnapshot(out h1Shapes,
                        out h1Generation, out shapeError);
                var shapes = h1Shapes;
                long shapeCacheGeneration = h1Generation;
                if (!hasShapes ||
                    shapes?.EncodeShapeEvidence == null ||
                    !ReferenceEquals(shapes.EncodeShapeEvidence, encodeShapeEvidence) ||
                    shapeCacheGeneration != encodeShapeCacheGeneration ||
                    (attempt.IsNativeBootstrapH1Attempt
                        ? !attempt.IsNativeBootstrapH1EncodeShapeCurrent(
                            encodeShapeEvidence, encodeShapeCacheGeneration)
                        : !IsNativePayloadEncodeEvidenceCurrent(encodeShapeEvidence,
                            encodeShapeCacheGeneration, shapes)))
                {
                    Refuse("the owned native payload encoder-shape evidence is missing or stale" +
                        (string.IsNullOrEmpty(shapeError) ? string.Empty : ": " + shapeError));
                    step.Dispose();
                    return;
                }

                if (!ReferenceEquals(executingNativePayloadDelay, this) ||
                    Volatile.Read(ref delayedActionStarted) != 1 ||
                    Volatile.Read(ref saveGameReturned) != 1 ||
                    Volatile.Read(ref actionReturned) != 1 ||
                    !IsCurrent(true) ||
                    !IsExactWriterCallback(writerCallback, slot, save, shapes) ||
                    slot == null || ReferenceEquals(slot, attempt.NativePayloadPriorSlot) ||
                    !ReferenceEquals(slot, allocatorSlot) ||
                    !ReferenceEquals(save, attempt.NativePayloadSave) ||
                    !ReferenceEquals(slot.linked_save, save) ||
                    string.IsNullOrWhiteSpace(generatedFilename) ||
                    !string.Equals(slot.filename_no_extension, generatedFilename,
                        StringComparison.Ordinal) ||
                    Interlocked.CompareExchange(ref metadataCaptureStarted, 1, 0) != 0)
                {
                    Refuse("the exact native delayed allocator did not reach one matching pre-writer slot call" +
                        (string.IsNullOrEmpty(shapeError) ? string.Empty : ": " + shapeError));
                    step.Dispose();
                    return;
                }

                if (!attempt.IsNativePayloadOwnerPassiveCurrent(this, slot, save))
                {
                    Refuse("the exact native save/slot owner changed before metadata capture");
                    step.Dispose();
                    return;
                }

                // Vanilla allocates a new-game slot without PrepareForSave, so
                // the initial world-creation save would carry no title. Fill
                // the fields that do not need the zone system, which is not
                // initialized before native startup; leave stats untouched.
                if (slot.stats == null && slot.real_time == null &&
                    slot.game_time == 0f && slot.version == 0f)
                {
                    float initialGameTime = MainGame.game_time;
                    slot.real_time = DateTime.Now.ToString("HH:mm, dd MMM yyyy");
                    slot.game_time = float.IsNaN(initialGameTime) ||
                        float.IsInfinity(initialGameTime) ? 0f : initialGameTime;
                    slot.version = LazyConsts.VERSION;
                }

                if (!CheckpointNativeCaptureGate.TryAcquireCheckpointLease(
                        out CheckpointNativeCaptureGate.NativeCaptureLease lease,
                        out string gateError))
                {
                    Refuse("the native metadata serializer lease was unavailable: " + gateError);
                    step.Dispose();
                    return;
                }

                using (lease)
                {
                    string json = null;
                    step.Restart("slot ToJSON", "Saving The World");
                    try
                    {
                        if (!attempt.IsNativePayloadOwnerPassiveCurrent(this, slot, save))
                        {
                            Refuse("the slot or Attempt changed before native ToJSON");
                            return;
                        }

                        using (CheckpointNativeCaptureGate.NativeCapturePermit permit =
                            CheckpointNativeCaptureGate.MintPermit(lease,
                                CheckpointNativeCaptureGate.NativeStage.SlotToJson,
                                slot, save))
                        {
                            SetNativeSaveDiagnosticPhase(
                                NativeSaveDiagnosticPhaseSlotToJson);
                            json = slot.ToJSON();
                            if (!permit.IsConsumed)
                            {
                                Refuse("the exact slot ToJSON permit was not consumed");
                                return;
                            }
                        }

                        if (!IsCurrent(true) ||
                            !attempt.IsNativePayloadOwnerPassiveCurrent(this, slot, save) ||
                            !string.Equals(slot.filename_no_extension, generatedFilename,
                                StringComparison.Ordinal) ||
                            !ReferenceEquals(slot.linked_save, save) || string.IsNullOrEmpty(json))
                        {
                            Refuse("the actual slot/save changed while native ToJSON was running");
                            return;
                        }

                        int jsonByteCount = NativeInfoUtf8.GetByteCount(json);
                        if (jsonByteCount <= 0 ||
                            jsonByteCount > NativeBootstrapNativeInfoFormat2.MaxInfoBytes)
                        {
                            Refuse("the actual slot metadata exceeds the bounded NativeInfo format-2 payload size");
                            return;
                        }

#if NATIVE_BOOTSTRAP_BOUNDARY_TEST
                        Interlocked.Increment(ref nativeInfoByteCopyCountForTest);
#endif
                        byte[] exactBytes = NativeInfoUtf8.GetBytes(json);
                        string metadataError = string.Empty;
                        if (exactBytes.Length != jsonByteCount || exactBytes.Length == 0 ||
                            exactBytes.Length > NativeBootstrapNativeInfoFormat2.MaxInfoBytes ||
                            !NativeBootstrapNativeInfoFormat2.IsExact(
                                exactBytes, out metadataError))
                        {
                            Refuse("the real native slot descriptor did not match explicit NativeInfo format 2: " +
                                metadataError);
                            return;
                        }

                        string exactSlotName = slot.filename_no_extension;
                        if (!IsCurrent(true) ||
                            !attempt.IsNativePayloadOwnerPassiveCurrent(this, slot, save) ||
                            !string.Equals(exactSlotName, generatedFilename,
                                StringComparison.Ordinal))
                        {
                            Refuse("the exact native slot name changed before it could be frozen");
                            return;
                        }

                        var candidate = new NativeBootstrapInitialNativeInfoCapture(
                            slot, save, exactSlotName, exactBytes);
                        step.Restart("map scope admission", "Saving The World");
                        SetNativeSaveDiagnosticPhase(
                            NativeSaveDiagnosticPhaseMapScopeAdmission);
                        if (!TryBeginNativeBootstrapMapCapture(candidate))
                        {
                            return;
                        }

#if NATIVE_BOOTSTRAP_BOUNDARY_TEST
                        Interlocked.Increment(
                            ref nativeMapCandidateAllocationCountForTest);
#endif
                        var isolatedMap = new SerializableGameMap();
                        if (!IsCurrentForNativeBootstrapMapCapture(isolatedMap,
                                candidate))
                            return;

                        step.Restart("native map capture", null);
                        // The per-object fences inside reuse a fresh full proof
                        // briefly; publication suspends that, and the
                        // post-capture fences below run in full.
                        using (NativeBootstrapFenceMemo.Enter())
                            CampaignMapManifestPatches.CaptureOwnedNativeBootstrapMap(
                                isolatedMap, this, candidate);

                        step.Restart("post-capture fences", "Publishing The World Checkpoint");
                        if (!IsCurrentForNativeBootstrapMapCapture(isolatedMap,
                                candidate) ||
                            !IsOwnedNativePayloadBackingContentCurrent(out _))
                        {
                            Refuse("the actual slot metadata or isolated map owner changed before its private field snapshot");
                            return;
                        }

                        step.Restart("map field snapshot", "Publishing The World Checkpoint");
                        SetNativeSaveDiagnosticPhase(
                            NativeSaveDiagnosticPhasePrivateMapSnapshot);
                        NativeBootstrapMapFieldSnapshot mapSnapshot = null;
                        string snapshotError = string.Empty;
                        if (!IsCurrentForNativeBootstrapMapCapture(isolatedMap,
                                candidate) ||
                            !NativeBootstrapMapFieldSnapshot.TryCreate(isolatedMap,
                                out mapSnapshot, out snapshotError) ||
                            mapSnapshot == null)
                        {
                            Refuse("the guarded initial map could not be reduced to a private fixed-schema field snapshot" +
                                (string.IsNullOrEmpty(snapshotError) ? string.Empty :
                                    ": " + snapshotError));
                            return;
                        }

#if NATIVE_BOOTSTRAP_BOUNDARY_TEST
                        Interlocked.Increment(
                            ref nativeMapFieldSnapshotAllocationCountForTest);
#endif

                        if (!IsCurrentForNativeBootstrapMapCapture(isolatedMap,
                                candidate) || !IsCurrent(true) ||
                            !attempt.IsNativePayloadOwnerActiveCurrent(this, save,
                                attempt.NativePayloadInventory) ||
                            !IsOwnedNativePayloadBackingContentCurrent(out _))
                        {
                            Refuse("the exact authenticated owner changed before initial GameSave root capture");
                            return;
                        }

                        step.Restart("root snapshot", "Publishing The World Checkpoint");
                        SetNativeSaveDiagnosticPhase(
                            NativeSaveDiagnosticPhaseRootSnapshot);
                        NativeBootstrapInitialGameSaveSnapshot rootSnapshot = null;
                        string rootSnapshotError = string.Empty;
                        if (!NativeBootstrapInitialGameSaveSnapshot.TryCreate(save,
                                mapSnapshot, out rootSnapshot, out rootSnapshotError) ||
                            rootSnapshot == null ||
                            !IsCurrentForNativeBootstrapMapCapture(isolatedMap,
                                candidate) || !IsCurrent(true) ||
                            !attempt.IsNativePayloadOwnerActiveCurrent(this, save,
                                attempt.NativePayloadInventory) ||
                            !IsOwnedNativePayloadBackingContentCurrent(out _))
                        {
                            Refuse("the exact authenticated owner or initial 45-field GameSave root changed during capture" +
                                (string.IsNullOrEmpty(rootSnapshotError) ? string.Empty :
                                    ": " + rootSnapshotError));
                            return;
                        }

#if NATIVE_BOOTSTRAP_BOUNDARY_TEST
                        Interlocked.Increment(
                            ref nativeInitialGameSaveSnapshotAllocationCountForTest);
#endif

                        step.Restart("root serializer probe", "Publishing The World Checkpoint");
                        // This detached code-owned root probe establishes the
                        // exact GameSave header as well as primitive modes.
                        // It never receives live or peer-owned save content.
                        Func<bool> rootOwnerFence = () =>
                            IsCurrent(true) &&
                            IsCurrentForNativeBootstrapMapCapture(isolatedMap,
                                candidate) &&
                            attempt.IsNativePayloadOwnerActiveCurrent(this, save,
                                attempt.NativePayloadInventory) &&
                            attempt.IsNativePayloadBootstrapMapMetadataCurrent(
                                this, candidate) &&
                            IsOwnedNativePayloadBackingContentCurrent(out _);
                        if (!rootOwnerFence())
                        {
                            Refuse("the exact native owner changed before detached initial-root serializer probing");
                            return;
                        }

                        NativeSerializerInitialGameSaveProfile rootProfile = null;
                        string rootProfileError = string.Empty;
                        IDisposable h1PrivateProbeScope = null;
                        SetNativeSaveDiagnosticPhase(
                            NativeSaveDiagnosticPhasePrivateSerializerProbe);
                        if (attempt.IsNativeBootstrapH1Attempt &&
                            (!attempt.TryBeginNativeBootstrapH1PrivateProbeScope(
                                 out h1PrivateProbeScope) || h1PrivateProbeScope == null ||
                             !rootOwnerFence()))
                        {
                            h1PrivateProbeScope?.Dispose();
                            Refuse("the exact deferred payload owner could not consume its one private H1 root-probe stage");
                            return;
                        }

                        bool rootProfileProbed;
                        try
                        {
                            // The probe's inner fences reuse a fresh full proof
                            // briefly; the closing fence below runs in full.
                            using (NativeBootstrapFenceMemo.Enter())
                                rootProfileProbed = attempt.IsNativeBootstrapH1Attempt
                                    ? NativeSerializerInitialGameSaveProfileProbe.TryProbeH1(
                                        rootOwnerFence,
                                        attempt.NativeH1PayloadAdmission?.SerializerClosure,
                                        out rootProfile, out rootProfileError)
                                    : NativeSerializerInitialGameSaveProfileProbe.TryProbe(
                                        rootOwnerFence, out rootProfile, out rootProfileError);
                        }
                        finally { h1PrivateProbeScope?.Dispose(); }
                        if (!rootProfileProbed || rootProfile == null ||
                            !attempt.IsNativeInitialRootProfileCurrent(rootProfile) ||
                            !rootOwnerFence())
                        {
                            Refuse("the exact native owner or detached initial-root serializer evidence changed during probing" +
                                (string.IsNullOrEmpty(rootProfileError) ? string.Empty :
                                    ": " + rootProfileError));
                            return;
                        }

                        step.Restart("map fragment encode", "Publishing The World Checkpoint");
                        if (!IsCurrent(true) ||
                            !IsCurrentForNativeBootstrapMapCapture(isolatedMap,
                                candidate) ||
                            !attempt.IsNativePayloadOwnerActiveCurrent(this, save,
                                attempt.NativePayloadInventory))
                        {
                            Refuse("the exact native owner changed before bounded root frame encoding");
                            return;
                        }

                        SetNativeSaveDiagnosticPhase(
                            NativeSaveDiagnosticPhaseFrameEncoding);
                        NativeBootstrapMapBinaryFragment mapFragment = null;
                        string fragmentError = string.Empty;
                        if (!NativeBootstrapMapBinaryFragment.TryCreate(mapSnapshot,
                                rootProfile.CopyPreflightProfile(), out mapFragment,
                                out fragmentError) || mapFragment == null ||
                            !IsCurrent(true) ||
                            !IsCurrentForNativeBootstrapMapCapture(isolatedMap,
                                candidate) ||
                            !attempt.IsNativePayloadOwnerActiveCurrent(this, save,
                                attempt.NativePayloadInventory) ||
                            !IsOwnedNativePayloadBackingContentCurrent(out _))
                        {
                            Refuse("the exact native owner or immutable map snapshot changed during bounded fragment encoding" +
                                (string.IsNullOrEmpty(fragmentError) ? string.Empty :
                                    ": " + fragmentError));
                            return;
                        }

#if NATIVE_BOOTSTRAP_BOUNDARY_TEST
                        Interlocked.Increment(
                            ref nativeMapBinaryFragmentAllocationCountForTest);
#endif

                        step.Restart("initial frame encode", "Publishing The World Checkpoint");
                        NativeBootstrapInitialGameSaveBinary initialFrame = null;
                        string frameError = string.Empty;
                        if (!rootOwnerFence() ||
                            !NativeBootstrapMapBinaryFragment.TryCreateInitialGameSaveFrame(
                                rootSnapshot, rootProfile, out initialFrame,
                                out frameError) || initialFrame == null ||
                            !rootOwnerFence())
                        {
                            Refuse("the exact authenticated owner or immutable initial GameSave frame changed during bounded encoding" +
                                (string.IsNullOrEmpty(frameError) ? string.Empty :
                                    ": " + frameError));
                            return;
                        }

#if NATIVE_BOOTSTRAP_BOUNDARY_TEST
                        Interlocked.Increment(
                            ref nativeInitialGameSaveFrameAllocationCountForTest);
                        Action beforeStore = NativeBootstrapInitialGameSaveTestSeam.BeforeStoreForTest;
                        NativeBootstrapInitialGameSaveTestSeam.BeforeStoreForTest = null;
                        beforeStore?.Invoke();
#endif
                        step.Restart("store handoff", "Writing The World Checkpoint");
                        SetNativeSaveDiagnosticPhase(
                            NativeSaveDiagnosticPhaseCapturedStoreHandoff);
                        if (!IsCurrentForNativeBootstrapMapCapture(isolatedMap,
                                candidate) ||
                            !rootOwnerFence() ||
                            !attempt.StoreNativePayloadCapture(this, candidate,
                                mapSnapshot, mapFragment, rootSnapshot,
                                rootProfile, initialFrame) ||
                            !IsCurrentForNativeBootstrapMapCapture(isolatedMap,
                                candidate))
                        {
                            Refuse("the actual slot metadata, map/root snapshots, detached root profile, and bounded initial GameSave frame could not be retained together under their exact Attempt");
                            return;
                        }
                        Volatile.Write(ref metadataCaptured, 1);
                        if (IsLoadProgressOn())
                            NoteLoadProgress("native capture encoded: initial frame " +
                                initialFrame.Length + " bytes, map fragment " +
                                mapFragment.Length + " bytes");
                    }
                    catch (Exception exception)
                    {
                        Refuse("native initial slot metadata, map/root snapshot, or bounded frame capture failed: " +
                            exception.GetType().Name);
                    }
                    finally { step.Dispose(); }
                }
                ReportLoadFenceCountersAt("after capture");
            }

            private bool IsExactWriterCallback(
                PlatformSpecific.OnSaveCompleteDelegate callback,
                SaveSlotData slot, GameSave save,
                NativeCampaignBootstrapIngress.NativePayloadShapes shapes)
            {
                if (callback == null || callback.GetInvocationList().Length != 1 ||
                    shapes == null ||
                    !callback.Method.Equals(shapes.SaveGameWriterCompletion) ||
                    callback.Target == null ||
                    callback.Target.GetType() != shapes.WriterCompletionDeclaringType)
                    return false;
                try
                {
                    object delayedTarget = originalDelayedAction?.Target;
                    return delayedTarget != null &&
                        ReferenceEquals(callback.Target, delayedTarget) &&
                        IsExactDirectCapture(delayedTarget, shapes, slot, save,
                            heldCompletion, callback) &&
                        ReferenceEquals(shapes.SaveGameDelayedCachedCompletionField.GetValue(
                            delayedTarget), callback) &&
                        ReferenceEquals(shapes.SaveGameWriterSlotField.GetValue(
                            callback.Target), slot) &&
                        ReferenceEquals(shapes.SaveGameWriterSaveField.GetValue(
                            callback.Target), save) &&
                        ReferenceEquals(shapes.SaveGameWriterOriginalCallbackField.GetValue(
                            callback.Target), heldCompletion);
                }
                catch (Exception) { return false; }
            }

            private void HoldNativeCompletion(SaveSlotData ignored)
            {
                GC.KeepAlive(originalCompletion);
                Refuse("the original SaveGame success callback remained held and must not be released by capture");
            }

            /// <summary>
            /// Hands the exact original SaveGame success callback to the H2
            /// native release exactly once, on the owner thread, after the
            /// native action returned, the delayed writer boundary consumed the
            /// native write, and metadata capture completed. The held refuser
            /// is never invoked; the returned delegate is the same one SaveGame
            /// received, still bound to the exact effective loaded callback.
            /// </summary>
            internal bool TryClaimHeldNativeCompletion(
                out PlatformSpecific.OnSaveCompleteDelegate completion, out string error)
            {
                completion = null;
                error = "the exact held native completion was unavailable for release";
                PlatformSpecific.OnSaveCompleteDelegate original = originalCompletion;
                if (threadId != Thread.CurrentThread.ManagedThreadId ||
                    Volatile.Read(ref refused) != 0 ||
                    Volatile.Read(ref actionReturned) != 1 ||
                    Volatile.Read(ref playerClearObserved) != 1 ||
                    Volatile.Read(ref introStoreObserved) != 1 ||
                    Volatile.Read(ref saveGameStarted) != 1 ||
                    Volatile.Read(ref metadataCaptured) != 1 ||
                    delayTimerRecord == null || !delayTimerRecord.CallbackCompleted ||
                    original == null || original.GetInvocationList().Length != 1 ||
                    originalAction.GetInvocationList().Length != 1 ||
                    !TryGetOwnedNativePayloadShapes(out var shapes, out error) ||
                    !original.Method.Equals(shapes.Bootstrap.OnSaveComplete) ||
                    !ReferenceEquals(original.Target, originalAction.Target) ||
                    !ReferenceEquals(shapes.Bootstrap.OnNewGameLoadedDelegate.GetValue(
                        originalAction.Target), attempt.NativePayloadEffectiveLoaded))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the held native completion no longer matched its exact original delegate";
                    return false;
                }
                if (Interlocked.CompareExchange(ref heldCompletionClaimed, 1, 0) != 0 ||
                    !ReferenceEquals(Interlocked.Exchange(ref originalCompletion, null),
                        original))
                {
                    error = "the exact held native completion was claimed more than once";
                    return false;
                }
                completion = original;
                error = string.Empty;
                return true;
            }

            internal void Refuse(string reason)
            {
                if (Interlocked.Exchange(ref refused, 1) == 0)
                    attempt.Fail(reason);
            }
        }

        private static void InvokeRetainedNativeAction(Action callback)
        {
#if NATIVE_BOOTSTRAP_BOUNDARY_TEST
            NativeBootstrapRuntimeTestBoundary.InvokeRetainedAction(callback);
#else
            callback();
#endif
        }

        internal sealed partial class Attempt
        {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
            internal string ActiveOwnerFailureForTest { get; private set; }
            private void NoteActiveOwnerFailureForTest(string reason)
            {
                if (ActiveOwnerFailureForTest == null)
                    ActiveOwnerFailureForTest = reason;
            }
#endif

            // Default builds fail closed if the H1 partial is absent. Only
            // explicitly labeled capture-only boundary tests may omit it.
            private int nativeBootstrapH1PostActionHookInvoked;
            private int nativeBootstrapH1PostActionHookSucceeded;
            private int nativeBootstrapH1PostActionHookDeferred;
            private int nativeBootstrapH1PostActionPhasesStarted;
            partial void AfterNativePayloadActionForH1(NativePayloadOwner owner);

            /// <summary>
            /// True when the post-unwind hook either finished successfully or
            /// handed its phases to a later frame. A handed-off hook reports
            /// its outcome there, through the same marker and the same owner
            /// refusal a synchronous refusal gets.
            /// </summary>
            internal bool NotifyNativePayloadActionCompleteForH1(
                NativePayloadOwner owner)
            {
                Volatile.Write(ref nativeBootstrapH1PostActionHookInvoked, 0);
                Volatile.Write(ref nativeBootstrapH1PostActionHookSucceeded, 0);
                Volatile.Write(ref nativeBootstrapH1PostActionHookDeferred, 0);
                Volatile.Write(ref nativeBootstrapH1PostActionPhasesStarted, 0);
                AfterNativePayloadActionForH1(owner);
                if (Volatile.Read(ref nativeBootstrapH1PostActionHookDeferred) == 1)
                    return true;
                if (Volatile.Read(ref nativeBootstrapH1PostActionHookInvoked) == 1)
                    return Volatile.Read(ref nativeBootstrapH1PostActionHookSucceeded) == 1;
#if NATIVE_BOOTSTRAP_CAPTURE_ONLY_BOUNDARY_TEST
                return true;
#else
                return false;
#endif
            }

            internal void MarkNativeBootstrapH1PostActionHookResult(bool succeeded)
            {
                Volatile.Write(ref nativeBootstrapH1PostActionHookSucceeded,
                    succeeded ? 1 : 0);
                Volatile.Write(ref nativeBootstrapH1PostActionHookInvoked, 1);
            }

            internal sealed class NativePayloadCapture
            {
                internal NativePayloadCapture(
                    NativeBootstrapInitialNativeInfoCapture metadata,
                    NativeBootstrapMapFieldSnapshot mapSnapshot,
                    NativeBootstrapMapBinaryFragment mapFragment,
                    NativeBootstrapInitialGameSaveSnapshot rootSnapshot,
                    NativeSerializerInitialGameSaveProfile rootProfile,
                    NativeBootstrapInitialGameSaveBinary initialFrame)
                {
                    Metadata = metadata;
                    MapSnapshot = mapSnapshot;
                    MapFragment = mapFragment;
                    RootSnapshot = rootSnapshot;
                    RootProfile = rootProfile;
                    H1PrivateProbeReceipt = rootProfile.H1PrivateProbeReceipt;
                    InitialFrame = initialFrame;
                }

                internal NativeBootstrapInitialNativeInfoCapture Metadata { get; }
                internal NativeBootstrapMapFieldSnapshot MapSnapshot { get; }
                internal NativeBootstrapMapBinaryFragment MapFragment { get; }
                internal NativeBootstrapInitialGameSaveSnapshot RootSnapshot { get; }
                internal NativeSerializerInitialGameSaveProfile RootProfile { get; }
                internal NativeBootstrapH1PrivateSerializerProbe.ProbeReceipt
                    H1PrivateProbeReceipt { get; }
                internal NativeBootstrapInitialGameSaveBinary InitialFrame { get; }
            }

            private NativePayloadOwner nativePayloadOwner;
            private NativePayloadCapture nativePayloadCapture;
            private readonly object nativePayloadCaptureGate = new object();

            internal MainGame NativePayloadGame => game;
            internal GameSave NativePayloadSave => newSave;
            internal Item NativePayloadInventory => freshInventory;
            internal string NativePayloadSaveFolder => saveFolder;
            internal SaveSlotData NativePayloadPriorSlot => priorSlot;
            internal GJCommons.VoidDelegate NativePayloadEffectiveLoaded => effectiveLoaded;
            internal NativePayloadCapture NativePayloadCaptureSnapshot =>
                Volatile.Read(ref nativePayloadCapture);
            internal NativeBootstrapInitialNativeInfoCapture NativePayloadMetadata =>
                NativePayloadCaptureSnapshot?.Metadata;
            internal NativeBootstrapMapFieldSnapshot NativePayloadMapFieldSnapshot =>
                NativePayloadCaptureSnapshot?.MapSnapshot;
            internal NativeBootstrapMapBinaryFragment NativePayloadMapBinaryFragment =>
                NativePayloadCaptureSnapshot?.MapFragment;
            internal NativeBootstrapInitialGameSaveSnapshot NativePayloadInitialGameSaveSnapshot =>
                NativePayloadCaptureSnapshot?.RootSnapshot;
            internal NativeSerializerInitialGameSaveProfile NativePayloadInitialGameSaveProfile =>
                NativePayloadCaptureSnapshot?.RootProfile;
            internal NativeBootstrapInitialGameSaveBinary NativePayloadInitialGameSaveBinary =>
                NativePayloadCaptureSnapshot?.InitialFrame;

            private bool TryCaptureOnlyNativePayloadBoundary()
            {
                string error = string.Empty;
                long shapeCacheGeneration = 0L;
                NativeCampaignBootstrapIngress.NativePayloadShapes shapes = null;
                if (!IsCurrent || Volatile.Read(ref inventoryCaptured) == 0 ||
                    Volatile.Read(ref secondTimerScheduled) == 0 ||
                    !ReferenceEquals(CurrentTimer?.Owner, this) ||
                    CurrentTimer.Ordinal != 2 || originalCompletion == null ||
                    freshProfileContent == null || profilePreparation != null ||
                    Interlocked.CompareExchange(ref nativeCompletionBoundaryReached,
                        1, 0) != 0 ||
                    !(IsNativeBootstrapH1Attempt
                        ? TryGetNativeBootstrapH1PayloadShapes(out shapes,
                            out shapeCacheGeneration, out error) &&
                          IsNativeBootstrapH1PayloadAdmissionCurrent(
                              nativeH1PayloadAdmission, out error)
                        : TryGetNativePayloadShapesSnapshot(out shapes,
                            out shapeCacheGeneration, out error) &&
                          NativeCampaignBootstrapPatches.TryPinInstalledNativePayloadPatchGraph(
                              out error)) ||
                    !NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes ||
                    !NativeCampaignBootstrapIngress.IsExactNativePayloadAction(
                        shapes, originalCompletion, effectiveLoaded, out error) ||
                    !IsNativePayloadOwnerPassiveCurrent(null, newSave, freshInventory))
                {
                    Fail("the exact native initial payload boundary could not be safely owned" +
                        (string.IsNullOrEmpty(error) ? string.Empty : ": " + error));
                    return false;
                }

                var owner = new NativePayloadOwner(this, originalCompletion,
                    shapes.EncodeShapeEvidence, shapeCacheGeneration,
                    Thread.CurrentThread.ManagedThreadId);
                if (Interlocked.CompareExchange(ref nativePayloadOwner, owner, null) != null)
                {
                    Fail("the exact native payload owner was minted more than once");
                    return false;
                }

                RunNativePayloadAction(owner, originalCompletion);
                if (!owner.IsCurrent(true))
                {
                    if (Volatile.Read(ref retired) == 0)
                        Fail("the held native initial save Action did not return under its exact Attempt");
                    return false;
                }
                // SaveGame schedules the genuine allocator on a later native
                // frame. Keep this Attempt and its one-shot owner active until
                // that callback reaches the pre-writer metadata boundary.
                return true;
            }

            internal bool IsNativePayloadOwnerPassiveCurrent(NativePayloadOwner candidate,
                GameSave save, Item inventory)
                => IsNativePayloadOwnerPassiveCurrent(candidate, save, inventory,
                    requireEncoderEvidence: true);

            internal bool IsNativeBootstrapH1OwnerPassiveCurrent(
                NativePayloadOwner candidate, GameSave save, Item inventory)
                => IsNativePayloadOwnerPassiveCurrent(candidate, save, inventory,
                    requireEncoderEvidence: false);

            private bool IsNativePayloadOwnerPassiveCurrent(NativePayloadOwner candidate,
                GameSave save, Item inventory, bool requireEncoderEvidence)
            {
                if (requireEncoderEvidence && IsNativeBootstrapH1Attempt)
                    return IsNativeBootstrapH1PayloadOwnerPassiveCurrent(candidate,
                        save, inventory);

                if (!IsNativePayloadOwnerPassiveIdentityCurrent(candidate, save,
                        inventory, requireEncoderEvidence) ||
                    !NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes ||
                    (requireEncoderEvidence &&
                     !IsNativeCallbackGraphCurrent(out _)))
                    return false;

                // The legacy graph check remains between passive reads; finish
                // by re-reading exact owner roots after that inspection.
                return IsNativePayloadOwnerPassiveIdentityCurrent(candidate, save,
                    inventory, requireEncoderEvidence);
            }

            private bool IsNativeBootstrapH1PayloadOwnerPassiveCurrent(
                NativePayloadOwner candidate, GameSave save, Item inventory)
            {
                NativeBootstrapH1PayloadAdmissionReceipt admission =
                    nativeH1PayloadAdmission;
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                Interlocked.Increment(
                    ref nativeBootstrapH1PassiveFenceCallsForTest);
#endif
                if (admission == null ||
                    !IsNativeBootstrapH1AdmissionIdentityCurrentForPassiveFence(
                        admission) ||
                    !IsNativePayloadOwnerPassiveIdentityCurrent(candidate, save,
                        inventory, requireEncoderEvidence: false) ||
                    (candidate != null &&
                        !candidate.IsBoundToNativeBootstrapH1Admission(this,
                            admission)) ||
                    !NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes)
                    return false;

                // Patch graph enumeration/sorting is not assumed callback-free.
                // The post-check below binds the result to the same admission,
                // owner, cache generation, and thread-local scope.
                if (!IsNativeBootstrapH1PayloadAdmissionCurrent(admission, out _))
                    return false;
                return IsNativeBootstrapH1AdmissionIdentityCurrentForPassiveFence(
                        admission) &&
                    IsNativePayloadOwnerPassiveIdentityCurrent(candidate, save,
                        inventory, requireEncoderEvidence: false) &&
                    (candidate == null ||
                        candidate.IsBoundToNativeBootstrapH1Admission(this,
                            admission)) &&
                    NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes;
            }

            private bool IsNativeBootstrapH1PayloadOwnerMapCaptureRuntimeCurrent(
                NativePayloadOwner owner, GameSave save, Item inventory,
                SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture metadata,
                NativeBootstrapH1PayloadAdmissionReceipt admission)
            {
                // One passive capture evaluation observes the loaded assembly
                // set once, at entry. Every nested runtime-identity read of
                // this evaluation reuses that observation, and the next
                // evaluation takes a new one when this scope has returned.
                using (NativeFenceAssemblyObservationScope.Enter())
                {
                    return IsNativeBootstrapH1PayloadOwnerMapCaptureRuntimeCurrentCore(
                        owner, save, inventory, map, metadata, admission);
                }
            }

            private bool IsNativeBootstrapH1PayloadOwnerMapCaptureRuntimeCurrentCore(
                NativePayloadOwner owner, GameSave save, Item inventory,
                SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture metadata,
                NativeBootstrapH1PayloadAdmissionReceipt admission)
            {
                if (owner == null || admission == null ||
                    !owner.IsNativeMapCaptureRuntimeIdentityScopeActive ||
                    !ReferenceEquals(nativePayloadOwner, owner) ||
                    !ReferenceEquals(nativeH1PayloadAdmission, admission) ||
                    !owner.IsBoundToNativeBootstrapH1Admission(this, admission) ||
                    !owner.IsExactNativeMapCaptureRuntimeIdentityScope(map,
                        metadata, admission) ||
                    !IsNativeBootstrapH1PayloadAdmissionRuntimeIdentityCurrent(
                        owner, map, metadata, admission, out _) ||
                    !IsNativePayloadOwnerPassiveIdentityCurrent(owner, save,
                        inventory, requireEncoderEvidence: false) ||
                    !NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes)
                    return false;

                if (!IsNativeBootstrapH1MapCapturePatchGraphCurrent(owner,
                        map, metadata, admission, out _))
                    return false;

                return ReferenceEquals(nativeH1PayloadAdmission, admission) &&
                    IsNativeBootstrapH1PayloadAdmissionRuntimeIdentityCurrent(
                        owner, map, metadata, admission, out _) &&
                    IsNativePayloadOwnerPassiveIdentityCurrent(owner, save,
                        inventory, requireEncoderEvidence: false) &&
                    NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes;
            }

            private bool IsNativeBootstrapH1PayloadAdmissionRuntimeIdentityCurrent(
                NativePayloadOwner owner, SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture metadata,
                NativeBootstrapH1PayloadAdmissionReceipt admission,
                out string error)
            {
                error = "the exact H1 map-capture runtime admission changed";
                if (owner == null || admission == null || metadata == null ||
                    !ReferenceEquals(nativeH1PayloadAdmission, admission) ||
                    !owner.IsNativeMapCaptureRuntimeIdentityScopeActive ||
                    !owner.IsBoundToNativeBootstrapH1Admission(this, admission) ||
                    !owner.TryObserveNativeMapCaptureAssemblySet(map, metadata,
                        admission, out Assembly[] loadedAssemblies,
                        out bool alreadyValidated))
                    return false;

                if (alreadyValidated)
                {
                    if (!ReferenceEquals(nativeH1PayloadAdmission, admission) ||
                        !IsNativeBootstrapH1AdmissionIdentityCurrentForPassiveFence(
                            admission) ||
                        !owner.IsExactNativeMapCaptureRuntimeIdentityScope(map,
                            metadata, admission))
                        return false;
                    error = string.Empty;
                    return true;
                }

                if (!NativeCampaignBootstrapCoordinator
                        .IsNativeBootstrapH1PayloadAdmissionRuntimeIdentityCurrent(
                            admission, loadedAssemblies, out error) ||
                    !owner.RememberNativeMapCaptureAssemblySetIfCurrent(map,
                        metadata, admission, loadedAssemblies))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the changed loaded assembly set failed H1 runtime identity validation";
                    return false;
                }

                error = string.Empty;
                return true;
            }

            internal bool IsNativeBootstrapH1MapCaptureEnvelopeIdentityCurrent(
                NativePayloadOwner owner, SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture metadata,
                NativeBootstrapH1PayloadAdmissionReceipt admission)
            {
                if (owner == null || admission == null || metadata == null ||
                    !ReferenceEquals(CurrentSnapshot(), this) ||
                    Volatile.Read(ref retired) != 0 ||
                    !ReferenceEquals(nativePayloadOwner, owner) ||
                    !ReferenceEquals(nativeH1PayloadAdmission, admission) ||
                    !ReferenceEquals(metadata.Save, newSave) ||
                    metadata.Slot == null ||
                    ReferenceEquals(metadata.Slot, priorSlot) ||
                    !ReferenceEquals(metadata.Slot, owner.NativePayloadSlot) ||
                    metadata.InfoFormatVersion != NativeBootstrapNativeInfoFormat2.InfoFormatVersion ||
                    !ReferenceEquals(metadata.Slot.linked_save, newSave) ||
                    !string.Equals(metadata.Slot.filename_no_extension,
                        owner.NativePayloadGeneratedFilename,
                        StringComparison.Ordinal) ||
                    !owner.IsBoundToNativeBootstrapH1Admission(this, admission) ||
                    !owner.IsExactNativeMapCaptureRuntimeIdentityScope(map,
                        metadata, admission) ||
                    !IsNativeBootstrapH1PayloadAdmissionIdentityCurrent(
                        admission, out _) ||
                    !IsNativePayloadOwnerPassiveIdentityCurrent(owner, newSave,
                        freshInventory, requireEncoderEvidence: false) ||
                    !NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes)
                    return false;

                // Recheck only stable Attempt, owner, shape-cache and root/session
                // identities. This envelope is deliberately callback-free and
                // does not hash backing images or enumerate the Harmony graph.
                return ReferenceEquals(CurrentSnapshot(), this) &&
                    Volatile.Read(ref retired) == 0 &&
                    ReferenceEquals(nativePayloadOwner, owner) &&
                    ReferenceEquals(nativeH1PayloadAdmission, admission) &&
                    owner.IsExactNativeMapCaptureRuntimeIdentityScope(map,
                        metadata, admission) &&
                    IsNativeBootstrapH1PayloadAdmissionIdentityCurrent(
                        admission, out _) &&
                    IsNativePayloadOwnerPassiveIdentityCurrent(owner, newSave,
                        freshInventory, requireEncoderEvidence: false) &&
                    NativeCampaignBootstrapPatches.HasNoActiveNativeMapReadScopes;
            }

            private bool IsNativeBootstrapH1MapCapturePatchGraphCurrent(
                NativePayloadOwner owner,
                SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture metadata,
                NativeBootstrapH1PayloadAdmissionReceipt admission,
                out string error)
            {
                error = "the exact H1 map-capture runtime owner changed";
                if (owner == null || admission == null ||
                    !owner.IsNativeMapCaptureRuntimeIdentityScopeActive ||
                    !ReferenceEquals(nativePayloadOwner, owner) ||
                    !ReferenceEquals(nativeH1PayloadAdmission, admission) ||
                    !owner.IsBoundToNativeBootstrapH1Admission(this, admission) ||
                    !IsNativeBootstrapH1PayloadAdmissionIdentityCurrent(
                        admission, out error) ||
                    !IsNativeBootstrapH1PayloadAdmissionRuntimeIdentityCurrent(
                        owner, map, metadata, admission, out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the exact H1 map-capture runtime owner changed";
                    return false;
                }
                return NativeCampaignBootstrapPatches
                    .IsPinnedNativeBootstrapH1PatchGraphRuntimeSnapshotCurrent(
                        admission.SerializerClosure,
                        admission.PatchGraphFingerprint,
                        admission.HarmonyOwnerId, out error);
            }

            internal bool IsNativeBootstrapH1AdmissionIdentityCurrentForPassiveFence(
                NativeBootstrapH1PayloadAdmissionReceipt admission) =>
                admission != null &&
                ReferenceEquals(nativeH1PayloadAdmission, admission) &&
                IsNativeBootstrapH1PayloadAdmissionIdentityCurrent(admission,
                    out _);

            internal bool IsNativePayloadOwnerPassiveIdentityCurrent(
                NativePayloadOwner candidate, GameSave save, Item inventory,
                bool requireEncoderEvidence)
            {
                try
                {
                    if (Volatile.Read(ref retired) != 0 ||
                        !ReferenceEquals(CurrentSnapshot(), this) ||
                        !ReferenceEquals(nativePayloadOwner, candidate) ||
                        (requireEncoderEvidence && candidate != null &&
                            !candidate.HasCurrentEncodeShapeEvidence) ||
                        Volatile.Read(ref nativeCompletionBoundaryReached) != 1 ||
                        Volatile.Read(ref inventoryCaptured) != 1 ||
                        Volatile.Read(ref secondTimerScheduled) != 1 ||
                        freshProfileContent == null ||
                        !ReferenceEquals(MainGame.me, game) || MainGame.game_started ||
                        !ReferenceEquals(game?.world, world) ||
                        !ReferenceEquals(game?.world_root, worldRoot) ||
                        !ReferenceEquals(game?.player, player) ||
                        !ReferenceEquals(game?.player_char, playerCharacter) ||
                        !NativePayloadOwnerRawSingletonIdentityCurrent() ||
                        !ReferenceEquals(gui?.saves, guiSaveMenu) ||
                        !ReferenceEquals(gui?.main_menu, mainMenu) ||
                        !ReferenceEquals(gui?.dialog, dialog) ||
                        !ReferenceEquals(LobbyGUI.Instance, lobbyGui) ||
                        !CapturedProfileStateCurrent ||
                        !ReferenceEquals(JoinerProfileManager.Instance, profiles) ||
                        !ReferenceEquals(OnlineCoopManager.Instance, online) ||
                        !ReferenceEquals(CosmeticsSync.Instance, cosmetics) ||
                        !lobby.IsInLobby || !lobby.IsHost ||
                        lobby.CurrentLobbyID.m_SteamID != lobbyId || lobbyId == 0UL ||
                        !ReferenceEquals(transport?.WorldEntryAdmissionSession, session) ||
                        !ReferenceEquals(transport?.ActiveWorldEntryAttempt, loadAttempt) ||
                        !ReferenceEquals(GameLoadSync.Instance, loadSync) ||
                        !ReferenceEquals(loadSync.CurrentWorldEntryCycle, cycle) ||
                        !ReferenceEquals(loadSync.CurrentWorldEntryAttempt, loadAttempt) ||
                        !loadSync.IsCurrentNativeReadOwner(cycle, loadAttempt) ||
                        loadAttempt == null || loadAttempt.WorldGenerationId != worldGenerationId ||
                        !loadAttempt.IsNewGame || session.Role != ActorOperationSessionRole.Host ||
                        session.LocalActorSteamId == 0UL ||
                        session.LocalActorSteamId != session.HostSteamId ||
                        session.LobbyId != lobbyId ||
                        !ActorOperationSession.TryGetCurrent(session.LobbyId,
                            session.LocalActorSteamId, session.HostSteamId,
                            out ActorOperationSessionBinding currentSession, out _) ||
                        !ReferenceEquals(currentSession, session) ||
                        !ActorOperationSession.TryGetLocalBinding(session.LobbyId,
                            session.LocalActorSteamId,
                            out ActorOperationSessionBinding localSession) ||
                        !ReferenceEquals(localSession, session) ||
                        !ReferenceEquals(game.save, save) ||
                        !ReferenceEquals(save, newSave) ||
                        !ReferenceEquals(game.save_slot, priorSlot) ||
                        !ReferenceEquals(inventory, freshInventory) ||
                        freshInventoryField == null ||
                        !ReferenceEquals(freshInventoryField.GetValue(save), inventory) ||
                        !PriorInventoryRootsCurrent(inventory) || origin == null ||
                        !origin.IsPassivelyBoundTo(game, world, worldRoot, out _))
                        return false;

                    return Volatile.Read(ref retired) == 0 &&
                        ReferenceEquals(CurrentSnapshot(), this) &&
                        ReferenceEquals(nativePayloadOwner, candidate) &&
                        (!requireEncoderEvidence || candidate == null ||
                            candidate.HasCurrentEncodeShapeEvidence) &&
                        ReferenceEquals(transport.WorldEntryAdmissionSession, session) &&
                        ReferenceEquals(transport.ActiveWorldEntryAttempt, loadAttempt) &&
                        ReferenceEquals(freshInventoryField.GetValue(save), inventory) &&
                        PriorInventoryRootsCurrent(inventory);
                }
                catch (Exception) { return false; }
            }

            /// <summary>
            /// Revalidates active actor/session/cohort/folder evidence at a
            /// native callback boundary. Each external read is followed by
            /// the complete passive fence before any later query can restore
            /// a changed value. The final return performs no native reads.
            /// </summary>
            internal bool IsNativePayloadOwnerActiveCurrent(NativePayloadOwner owner,
                GameSave save, Item inventory)
                => IsNativePayloadOwnerActiveCurrent(owner, save, inventory,
                    requireEncoderEvidence: true, verifyPatchGraph: true);

            internal bool IsNativeBootstrapH1OwnerActiveCurrent(
                NativePayloadOwner owner, GameSave save, Item inventory)
                => IsNativePayloadOwnerActiveCurrent(owner, save, inventory,
                    requireEncoderEvidence: false, verifyPatchGraph: true);

            internal bool IsNativeBootstrapH1OwnerActiveCurrentForMapCapture(
                NativePayloadOwner owner, GameSave save, Item inventory,
                SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture metadata,
                NativeBootstrapH1PayloadAdmissionReceipt admission)
            {
                return IsNativePayloadOwnerActiveCurrentCore(owner, save,
                    inventory, requireEncoderEvidence: false,
                    verifyPatchGraph: true,
                    () => IsNativeBootstrapH1PayloadOwnerMapCaptureRuntimeCurrent(
                        owner, save, inventory, map, metadata, admission),
                    () => IsNativeBootstrapH1MapCapturePatchGraphCurrent(owner,
                        map, metadata, admission, out _));
            }

            private bool IsNativePayloadOwnerActiveCurrent(NativePayloadOwner owner,
                GameSave save, Item inventory, bool requireEncoderEvidence,
                bool verifyPatchGraph)
                => IsNativePayloadOwnerActiveCurrentCore(owner, save, inventory,
                    requireEncoderEvidence, verifyPatchGraph, null, null);

            private bool IsNativePayloadOwnerActiveCurrentCore(
                NativePayloadOwner owner, GameSave save, Item inventory,
                bool requireEncoderEvidence, bool verifyPatchGraph,
                Func<bool> mapCapturePassiveFence,
                Func<bool> mapCapturePatchGraphFence)
            {
                try
                {
                    Func<bool> passiveFence = mapCapturePassiveFence ??
                        (() => IsNativePayloadOwnerPassiveCurrent(owner, save,
                            inventory, requireEncoderEvidence));
                    Func<bool> patchGraphFence = mapCapturePatchGraphFence ??
                        (() => IsNativeCallbackGraphCurrent(out _));
                    if (!passiveFence())
                    {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                        NoteActiveOwnerFailureForTest("initial passive owner fence");
#endif
                        return false;
                    }

                    if (verifyPatchGraph && !requireEncoderEvidence &&
                        !patchGraphFence())
                    {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                        NoteActiveOwnerFailureForTest("initial pinned native callback graph");
#endif
                        return false;
                    }
                    if (mapCapturePassiveFence != null && verifyPatchGraph &&
                        !requireEncoderEvidence && !passiveFence())
                        return false;

                    ulong actor = SteamUser.GetSteamID().m_SteamID;
                    if (!passiveFence() ||
                        actor == 0UL || actor != session.LocalActorSteamId)
                    {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                        NoteActiveOwnerFailureForTest("actor read or post-actor passive fence");
#endif
                        return false;
                    }

                    bool inLobby = lobby.IsInLobby;
                    if (!passiveFence() ||
                        !inLobby)
                    {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                        NoteActiveOwnerFailureForTest("lobby membership read or passive fence");
#endif
                        return false;
                    }

                    bool isHost = lobby.IsHost;
                    if (!passiveFence() ||
                        !isHost)
                    {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                        NoteActiveOwnerFailureForTest("host-role read or passive fence");
#endif
                        return false;
                    }

                    ulong currentLobby = lobby.CurrentLobbyID.m_SteamID;
                    if (!passiveFence() ||
                        currentLobby != lobbyId)
                    {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                        NoteActiveOwnerFailureForTest("lobby-id read or passive fence");
#endif
                        return false;
                    }

                    ulong host = lobby.GetLobbyOwner().m_SteamID;
                    if (!passiveFence() ||
                        host == 0UL || host != session.HostSteamId)
                    {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                        NoteActiveOwnerFailureForTest("host-owner read or passive fence");
#endif
                        return false;
                    }

                    int liveCount = lobby.GetLobbyMemberCount();
                    if (!passiveFence() ||
                        liveCount != loadAttempt.Roster.Count ||
                        liveCount > WorldEntryLoadAttempt.MaxRosterCount)
                    {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                        NoteActiveOwnerFailureForTest("lobby member count or passive fence");
#endif
                        return false;
                    }

                    var liveRoster = new HashSet<ulong>();
                    for (int index = 0; index < liveCount; index++)
                    {
                        ulong member = SteamMatchmaking.GetLobbyMemberByIndex(
                            new CSteamID { m_SteamID = lobbyId }, index).m_SteamID;
                        if (!passiveFence() ||
                            member == 0UL || !liveRoster.Add(member))
                        {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                            NoteActiveOwnerFailureForTest("lobby roster member or passive fence");
#endif
                            return false;
                        }
                    }

                    for (int index = 0; index < loadAttempt.Roster.Count; index++)
                    {
                        ulong required = loadAttempt.Roster[index];
                        if (!liveRoster.Contains(required)) return false;
                        if (required == session.LocalActorSteamId) continue;

                        bool admitted = lobby.IsPeerCompatibilityValidated(
                            new CSteamID { m_SteamID = required });
                        if (!passiveFence() ||
                            !admitted)
                        {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                            NoteActiveOwnerFailureForTest("peer validation or passive fence");
#endif
                            return false;
                        }
                    }

                    if (liveRoster.Count != loadAttempt.Roster.Count ||
                        !liveRoster.Contains(session.LocalActorSteamId) ||
                        !liveRoster.Contains(session.HostSteamId))
                    {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                        NoteActiveOwnerFailureForTest("accepted cohort identity");
#endif
                        return false;
                    }

                    string currentFolder = PlatformSpecific.GetSaveFolder();
                    if (!passiveFence() ||
                        !string.Equals(currentFolder, saveFolder,
                            StringComparison.Ordinal))
                    {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                        NoteActiveOwnerFailureForTest("save-folder read or passive fence");
#endif
                        return false;
                    }

                    bool finalPassive = passiveFence();
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                    if (!finalPassive) NoteActiveOwnerFailureForTest("final passive owner fence");
#endif
                    if (!finalPassive) return false;
                    if (!verifyPatchGraph || requireEncoderEvidence) return true;
                    return patchGraphFence() &&
                        (mapCapturePassiveFence == null || passiveFence());
                }
                catch (Exception)
                {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
                    NoteActiveOwnerFailureForTest("exception in active owner fence");
#endif
                    return false;
                }
            }

            internal bool IsNativePayloadBootstrapMapMetadataCurrent(
                NativePayloadOwner owner,
                NativeBootstrapInitialNativeInfoCapture candidate)
            {
                if (candidate == null ||
                    !IsNativePayloadOwnerPassiveCurrent(owner, candidate.Save,
                        freshInventory) ||
                    !ReferenceEquals(candidate.Save, newSave) ||
                    candidate.Slot == null ||
                    ReferenceEquals(candidate.Slot, priorSlot) ||
                    !ReferenceEquals(candidate.Slot, owner?.NativePayloadSlot) ||
                    candidate.InfoFormatVersion != NativeBootstrapNativeInfoFormat2.InfoFormatVersion ||
                    !ReferenceEquals(candidate.Slot.linked_save, newSave))
                    return false;
                return owner != null && owner.HasCurrentEncodeShapeEvidence &&
                    string.Equals(candidate.Slot.filename_no_extension,
                        owner.NativePayloadGeneratedFilename, StringComparison.Ordinal);
            }

            internal bool IsNativePayloadBootstrapMapMetadataRuntimeCurrent(
                NativePayloadOwner owner, SerializableGameMap map,
                NativeBootstrapInitialNativeInfoCapture candidate,
                NativeBootstrapH1PayloadAdmissionReceipt admission)
            {
                if (candidate == null || owner == null || admission == null ||
                    !ReferenceEquals(nativeH1PayloadAdmission, admission) ||
                    !ReferenceEquals(candidate.Save, newSave) ||
                    candidate.Slot == null ||
                    ReferenceEquals(candidate.Slot, priorSlot) ||
                    !ReferenceEquals(candidate.Slot, owner.NativePayloadSlot) ||
                    candidate.InfoFormatVersion != NativeBootstrapNativeInfoFormat2.InfoFormatVersion ||
                    !ReferenceEquals(candidate.Slot.linked_save, newSave) ||
                    !string.Equals(candidate.Slot.filename_no_extension,
                        owner.NativePayloadGeneratedFilename, StringComparison.Ordinal) ||
                    !owner.IsBoundToNativeBootstrapH1Admission(this, admission))
                    return false;

                return IsNativeBootstrapH1PayloadOwnerMapCaptureRuntimeCurrent(
                    owner, candidate.Save, freshInventory, map, candidate,
                    admission);
            }

            internal bool StoreNativePayloadCapture(NativePayloadOwner owner,
                NativeBootstrapInitialNativeInfoCapture candidate,
                NativeBootstrapMapFieldSnapshot mapSnapshot,
                NativeBootstrapMapBinaryFragment mapFragment,
                NativeBootstrapInitialGameSaveSnapshot rootSnapshot,
                NativeSerializerInitialGameSaveProfile rootProfile,
                NativeBootstrapInitialGameSaveBinary initialFrame)
            {
                if (candidate == null || mapSnapshot == null || mapFragment == null ||
                    rootSnapshot == null || rootProfile == null || initialFrame == null ||
                    !IsNativeInitialRootProfileCurrent(rootProfile) || initialFrame.Length <=
                        NativeSaveBinaryPreflight.HeaderBytes + sizeof(int) ||
                    !IsNativePayloadBootstrapMapMetadataCurrent(owner, candidate) ||
                    !IsNativePayloadOwnerActiveCurrent(owner, newSave,
                        freshInventory))
                    return false;
                var captured = new NativePayloadCapture(candidate, mapSnapshot,
                    mapFragment, rootSnapshot, rootProfile, initialFrame);
                lock (NativePayloadShapesCacheGate)
                {
                    lock (nativePayloadCaptureGate)
                    {
                        if (owner == null || !owner.HasCurrentEncodeShapeEvidence ||
                            Volatile.Read(ref nativePayloadCapture) != null ||
                            !IsNativePayloadBootstrapMapMetadataCurrent(owner,
                                candidate) ||
                            !IsNativeInitialRootProfileCurrent(rootProfile) ||
                            !IsNativePayloadOwnerActiveCurrent(owner, newSave,
                                freshInventory))
                            return false;

                        Volatile.Write(ref nativePayloadCapture, captured);
                        if (IsNativePayloadBootstrapMapMetadataCurrent(owner,
                                candidate) &&
                            IsNativeInitialRootProfileCurrent(rootProfile) &&
                            ReferenceEquals(captured.H1PrivateProbeReceipt,
                                rootProfile.H1PrivateProbeReceipt) &&
                            IsNativePayloadOwnerActiveCurrent(owner, newSave,
                                freshInventory) &&
                            ReferenceEquals(Volatile.Read(ref nativePayloadCapture),
                                captured))
                            return true;

                        Interlocked.CompareExchange(ref nativePayloadCapture,
                            null, captured);
                        return false;
                    }
                }
            }

            internal void ClearNativePayloadCapture()
            {
                lock (nativePayloadCaptureGate)
                    Volatile.Write(ref nativePayloadCapture, null);
            }

            internal bool IsNativePayloadOwnerPassiveCurrent(NativePayloadOwner candidate) =>
                IsNativePayloadOwnerPassiveCurrent(candidate, newSave, freshInventory);

            internal bool RefuseUnownedNativeSave(GameSave save)
            {
                if (nativePayloadOwner == null || !ReferenceEquals(save, newSave) ||
                    Volatile.Read(ref retired) != 0)
                    return false;
                Fail("an unowned native save call targeted the privately held initial campaign save");
                return true;
            }

            internal bool IsNativePayloadOwnerPassiveCurrent(NativePayloadOwner owner,
                SaveSlotData slot, GameSave save)
            {
                return IsNativePayloadOwnerPassiveCurrent(owner, save, freshInventory) &&
                    slot != null && !ReferenceEquals(slot, priorSlot) &&
                    ReferenceEquals(slot.linked_save, save);
            }
        }
    }
}
