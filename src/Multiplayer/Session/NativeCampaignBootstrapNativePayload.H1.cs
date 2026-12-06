using System;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using GraveyardKeeperCoop.Patches;

namespace GraveyardKeeperCoop.Multiplayer
{
    internal static partial class NativeCampaignBootstrapCoordinator
    {
        [ThreadStatic]
        private static int nativePayloadH1ShapeSnapshotMatchNesting;
        private static long nativePayloadH1ShapeSnapshotMatchCompletedCalls;
        private static long nativePayloadH1ShapeSnapshotMatchElapsedStopwatchTicks;
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
        private static int nativeBootstrapH1AggregateEntryChecksForTest;
        internal static int NativeBootstrapH1AggregateEntryChecksForTest =>
            Volatile.Read(ref nativeBootstrapH1AggregateEntryChecksForTest);
#endif
        private static readonly object NativePayloadH1ShapesCacheGate = new object();
        private static NativeCampaignBootstrapIngress.NativePayloadShapes
            nativePayloadH1Shapes;
        private static H1NativePayloadShapesAdmissionSnapshot
            nativePayloadH1ShapesAdmissionSnapshot;
        private static long nativePayloadH1ShapesCacheGeneration;

        /// <summary>
        /// Resolves H1's own passive payload shape cache. Discovery does not
        /// depend on PatchAll having installed the H1 adapters. Its typed
        /// construction evidence is raw-image backing evidence, not the
        /// legacy executable/no-patch graph.
        /// </summary>
        internal static bool TryResolveNativePayloadH1Shapes(
            out NativeCampaignBootstrapIngress.NativePayloadShapes shapes,
            out long generation, out object snapshotIdentity, out string error)
        {
            shapes = null;
            generation = 0L;
            snapshotIdentity = null;
            NativeCampaignBootstrapIngress.NativePayloadShapes cachedShapes;
            H1NativePayloadShapesAdmissionSnapshot cachedSnapshot;
            lock (NativePayloadH1ShapesCacheGate)
            {
                cachedShapes = nativePayloadH1Shapes;
                cachedSnapshot = nativePayloadH1ShapesAdmissionSnapshot;
                generation = nativePayloadH1ShapesCacheGeneration;
            }

            if (cachedShapes != null && cachedSnapshot != null &&
                cachedSnapshot.Matches(cachedShapes) &&
                IsNativePayloadH1BackingContentCurrent(cachedShapes, out _))
            {
                lock (NativePayloadH1ShapesCacheGate)
                {
                    if (ReferenceEquals(nativePayloadH1Shapes, cachedShapes) &&
                        ReferenceEquals(nativePayloadH1ShapesAdmissionSnapshot,
                            cachedSnapshot) &&
                        nativePayloadH1ShapesCacheGeneration == generation &&
                        cachedSnapshot.Matches(cachedShapes))
                    {
                        shapes = cachedShapes;
                        snapshotIdentity = cachedSnapshot;
                        error = string.Empty;
                        return true;
                    }
                }
            }

            lock (NativePayloadH1ShapesCacheGate)
            {
                if (ReferenceEquals(nativePayloadH1Shapes, cachedShapes) &&
                    ReferenceEquals(nativePayloadH1ShapesAdmissionSnapshot,
                        cachedSnapshot) && nativePayloadH1Shapes != null)
                {
                    nativePayloadH1Shapes = null;
                    nativePayloadH1ShapesAdmissionSnapshot = null;
                    nativePayloadH1ShapesCacheGeneration = unchecked(
                        nativePayloadH1ShapesCacheGeneration + 1L);
                }
            }

            NativeCampaignBootstrapIngress.NativePayloadShapes resolved;
            H1NativePayloadShapesAdmissionSnapshot admissionSnapshot = null;
            bool shapesAdmitted = false;
            if (!NativeCampaignBootstrapIngress.TryResolveNativePayloadH1Shapes(
                    out resolved, out error))
            {
                error = "H1 payload-shape ingress resolution failed" +
                    (string.IsNullOrEmpty(error)
                        ? " without a lower-level cause"
                        : ": " + error);
            }
            else if (!H1NativePayloadShapesAdmissionSnapshot.TryCreate(resolved,
                    out admissionSnapshot, out error))
            {
                error = "H1 payload-shape snapshot capture failed" +
                    (string.IsNullOrEmpty(error)
                        ? " without a lower-level cause"
                        : ": " + error);
            }
            else if (!admissionSnapshot.Matches(resolved))
            {
                error = "H1 payload-shape snapshot no longer matches the resolved shape";
            }
            else if (!IsNativePayloadH1BackingContentCurrent(resolved, out error))
            {
                error = "H1 payload construction backing is not current" +
                    (string.IsNullOrEmpty(error)
                        ? " without a lower-level cause"
                        : ": " + error);
            }
            else
            {
                shapesAdmitted = true;
            }

            if (!shapesAdmitted)
            {
                lock (NativePayloadH1ShapesCacheGate)
                {
                    if (nativePayloadH1Shapes != null)
                    {
                        nativePayloadH1Shapes = null;
                        nativePayloadH1ShapesAdmissionSnapshot = null;
                        nativePayloadH1ShapesCacheGeneration = unchecked(
                            nativePayloadH1ShapesCacheGeneration + 1L);
                    }
                }
                if (string.IsNullOrEmpty(error))
                    error = "the H1 native payload shape could not be retained";
                generation = 0L;
                return false;
            }

            lock (NativePayloadH1ShapesCacheGate)
            {
                nativePayloadH1Shapes = resolved;
                nativePayloadH1ShapesAdmissionSnapshot = admissionSnapshot;
                nativePayloadH1ShapesCacheGeneration = unchecked(
                    nativePayloadH1ShapesCacheGeneration + 1L);
                generation = nativePayloadH1ShapesCacheGeneration;
                shapes = resolved;
                snapshotIdentity = admissionSnapshot;
            }
            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Currentness-only check for a bound H1 receipt. A stale generation
        /// is never re-resolved or silently substituted during an Attempt.
        /// </summary>
        internal static bool IsNativePayloadH1ShapesCurrent(
            NativeCampaignBootstrapIngress.NativePayloadShapes shapes,
            long generation, object snapshotIdentity, out string error)
        {
            if (!IsNativePayloadH1ShapeCacheIdentityCurrent(shapes, generation,
                    snapshotIdentity, out error))
                return false;
            if (!IsNativePayloadH1BackingContentCurrent(shapes, out error))
                return false;
            return IsNativePayloadH1ShapeCacheIdentityCurrent(shapes, generation,
                snapshotIdentity, out error);
        }

        private static bool IsNativePayloadH1ShapeCacheIdentityCurrent(
            NativeCampaignBootstrapIngress.NativePayloadShapes shapes,
            long generation, object snapshotIdentity, out string error)
        {
            lock (NativePayloadH1ShapesCacheGate)
            {
                H1NativePayloadShapesAdmissionSnapshot snapshot =
                    nativePayloadH1ShapesAdmissionSnapshot;
                if (generation <= 0L ||
                    nativePayloadH1ShapesCacheGeneration != generation ||
                    !ReferenceEquals(nativePayloadH1Shapes, shapes) ||
                    !ReferenceEquals(snapshot, snapshotIdentity) || snapshot == null ||
                    !snapshot.Matches(shapes))
                {
                    error = "the bound H1 payload shape or cache generation changed";
                    return false;
                }
            }
            error = string.Empty;
            return true;
        }

        private static bool IsNativePayloadH1BackingContentCurrent(
            NativeCampaignBootstrapIngress.NativePayloadShapes shapes,
            out string error)
        {
            NativeBootstrapNativeConstructionImageAdmissionReceipt receipt =
                shapes?.H1ConstructionBacking?.ImageAdmissionReceipt;
            if (receipt == null)
            {
                error = "the H1 payload has no exact raw-image construction receipt";
                return false;
            }
            return receipt.IsBackingContentCurrent(out error);
        }

        internal static bool IsNativeBootstrapH1PayloadAdmissionCurrent(
            NativeBootstrapH1PayloadAdmissionReceipt admission, out string error)
        {
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
            Interlocked.Increment(ref nativeBootstrapH1AggregateEntryChecksForTest);
#endif
            if (!IsNativeBootstrapH1PayloadAdmissionIdentityCurrent(admission,
                    out error))
                return false;
            if (!NativeCampaignBootstrapPatches
                    .IsPinnedNativeBootstrapH1PatchGraphCurrent(
                        admission.SerializerClosure,
                        admission.PatchGraphFingerprint,
                        admission.HarmonyOwnerId, out error))
                return false;
            if (!IsNativeBootstrapH1PayloadAdmissionIdentityCurrent(admission,
                    out error))
                return false;
            error = string.Empty;
            return true;
        }

        internal static bool IsNativeBootstrapH1PayloadAdmissionRuntimeIdentityCurrent(
            NativeBootstrapH1PayloadAdmissionReceipt admission, out string error)
        {
            if (!IsNativeBootstrapH1PayloadAdmissionIdentityCurrent(admission,
                    out error))
                return false;
            if (!NativeBootstrapH1SerializerClosureAdmission.IsRuntimeIdentityCurrent(
                    admission.SerializerClosure, out error))
                return false;
            error = string.Empty;
            return true;
        }

        internal static bool IsNativeBootstrapH1PayloadAdmissionRuntimeIdentityCurrent(
            NativeBootstrapH1PayloadAdmissionReceipt admission,
            Assembly[] loadedAssemblies, out string error)
        {
            if (!IsNativeBootstrapH1PayloadAdmissionIdentityCurrent(admission,
                    out error))
                return false;
            if (!NativeBootstrapH1SerializerClosureAdmission.IsRuntimeIdentityCurrent(
                    admission.SerializerClosure, loadedAssemblies, out error))
                return false;
            error = string.Empty;
            return true;
        }

        private static bool IsNativeBootstrapH1PayloadAdmissionIdentityCurrent(
            NativeBootstrapH1PayloadAdmissionReceipt admission, out string error)
        {
            error = "the exact H1 payload admission receipt is missing";
            if (admission == null || admission.Construction == null ||
                admission.ConstructionBacking == null ||
                admission.SerializerClosure == null)
                return false;
            if (!admission.IsExactShape(admission.Shapes,
                    admission.ShapeCacheGeneration,
                    admission.ShapeSnapshotIdentity))
            {
                error = "the exact H1 payload admission shape or receipt changed";
                return false;
            }

            NativeBootstrapNativeConstructionImageAdmissionReceipt exactBacking =
                admission.ConstructionBacking.ImageAdmissionReceipt;
            if (exactBacking == null ||
                !admission.SerializerClosure.HasExactNativeBackingImages(
                    exactBacking))
            {
                error = "the H1 serializer closure is not held by the exact construction backing receipt";
                return false;
            }

            return IsNativePayloadH1ShapeCacheIdentityCurrent(admission.Shapes,
                admission.ShapeCacheGeneration, admission.ShapeSnapshotIdentity,
                out error);
        }

        private sealed class H1NativePayloadShapesAdmissionSnapshot
        {
            private sealed class FieldSnapshot
            {
                private readonly FieldInfo field;
                private readonly Func<object, object> rawGetter;
                private readonly object value;
                private readonly object[] arrayValues;

                internal FieldSnapshot(FieldInfo source, object sourceValue)
                {
                    field = source;
                    rawGetter = CreateRawGetter(source);
                    if (sourceValue is Array array)
                    {
                        value = array;
                        arrayValues = new object[array.Length];
                        for (int index = 0; index < array.Length; index++)
                            arrayValues[index] = array.GetValue(index);
                    }
                    else value = sourceValue;
                }

                internal bool Matches(object target)
                {
                    object current;
                    try
                    {
                        current = rawGetter == null
                            ? field.GetValue(target) : rawGetter(target);
                    }
                    catch (Exception)
                    {
                        if (rawGetter == null) return false;
                        try { current = field.GetValue(target); }
                        catch (Exception) { return false; }
                    }
                    if (value is Array expectedArray)
                    {
                        if (!ReferenceEquals(expectedArray, current) ||
                            !(current is Array actualArray) || actualArray.Rank != 1 ||
                            actualArray.Length != arrayValues.Length)
                            return false;
                        for (int index = 0; index < arrayValues.Length; index++)
                        {
                            object expected = arrayValues[index];
                            object actual = actualArray.GetValue(index);
                            if (expected == null || actual == null)
                            {
                                if (!ReferenceEquals(expected, actual)) return false;
                            }
                            else if (expected.GetType().IsValueType)
                            {
                                if (!expected.Equals(actual)) return false;
                            }
                            else if (!ReferenceEquals(expected, actual)) return false;
                        }
                        return true;
                    }
                    if (value == null || current == null)
                        return ReferenceEquals(value, current);
                    return value.GetType().IsValueType
                        ? value.Equals(current) : ReferenceEquals(value, current);
                }

                private static Func<object, object> CreateRawGetter(FieldInfo source)
                {
                    if (source == null || source.IsStatic ||
                        source.DeclaringType == null || source.DeclaringType.IsValueType ||
                        source.FieldType == null)
                        return null;
                    try
                    {
                        var getter = new DynamicMethod(
                            "native-h1-shape-field-" + source.Name,
                            typeof(object), new[] { typeof(object) },
                            source.DeclaringType, true);
                        ILGenerator generator = getter.GetILGenerator();
                        generator.Emit(OpCodes.Ldarg_0);
                        generator.Emit(OpCodes.Castclass, source.DeclaringType);
                        generator.Emit(OpCodes.Ldfld, source);
                        if (source.FieldType.IsValueType)
                            generator.Emit(OpCodes.Box, source.FieldType);
                        generator.Emit(OpCodes.Ret);
                        return (Func<object, object>)getter.CreateDelegate(
                            typeof(Func<object, object>));
                    }
                    catch (Exception)
                    {
                        return null;
                    }
                }
            }

            private readonly NativeCampaignBootstrapIngress.NativePayloadShapes shapes;
            private readonly NativeCampaignBootstrapIngress.NativeShapes bootstrap;
            private readonly FieldSnapshot[] payloadFields;
            private readonly FieldSnapshot[] bootstrapFields;
            private readonly NativeBootstrapEncodeShapeAdmission.NativeBootstrapEncodeShapeEvidence
                encodeEvidence;
            private readonly NativeBootstrapH1ConstructionBackingEvidence backingEvidence;
            private readonly NativeBootstrapNativeConstructionImageAdmissionReceipt imageReceipt;

            private H1NativePayloadShapesAdmissionSnapshot(
                NativeCampaignBootstrapIngress.NativePayloadShapes source,
                FieldSnapshot[] shapeFields, FieldSnapshot[] nativeFields)
            {
                shapes = source;
                bootstrap = source.Bootstrap;
                payloadFields = shapeFields;
                bootstrapFields = nativeFields;
                encodeEvidence = source.EncodeShapeEvidence;
                backingEvidence = source.H1ConstructionBacking;
                imageReceipt = backingEvidence?.ImageAdmissionReceipt;
            }

            internal bool Matches(
                NativeCampaignBootstrapIngress.NativePayloadShapes candidate)
            {
                int priorNesting = nativePayloadH1ShapeSnapshotMatchNesting;
                bool outermost = priorNesting == 0;
                long started = outermost ? Stopwatch.GetTimestamp() : 0L;
                nativePayloadH1ShapeSnapshotMatchNesting = priorNesting + 1;
                try
                {
                    return ReferenceEquals(shapes, candidate) && candidate != null &&
                        ReferenceEquals(bootstrap, candidate.Bootstrap) &&
                        ReferenceEquals(encodeEvidence, candidate.EncodeShapeEvidence) &&
                        ReferenceEquals(backingEvidence, candidate.H1ConstructionBacking) &&
                        ReferenceEquals(imageReceipt,
                            candidate.H1ConstructionBacking?.ImageAdmissionReceipt) &&
                        MatchesFields(payloadFields, candidate) &&
                        MatchesFields(bootstrapFields, candidate.Bootstrap);
                }
                finally
                {
                    nativePayloadH1ShapeSnapshotMatchNesting = priorNesting;
                    if (outermost)
                    {
                        long elapsed = Stopwatch.GetTimestamp() - started;
                        Interlocked.Increment(
                            ref nativePayloadH1ShapeSnapshotMatchCompletedCalls);
                        Interlocked.Add(
                            ref nativePayloadH1ShapeSnapshotMatchElapsedStopwatchTicks,
                            elapsed);
                    }
                }
            }

            private static bool MatchesFields(FieldSnapshot[] snapshots, object target)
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
                out H1NativePayloadShapesAdmissionSnapshot snapshot,
                out string error)
            {
                snapshot = null;
                error = "the H1 payload-shape snapshot has no exact backing receipt";
                try
                {
                    if (candidate == null || candidate.Bootstrap == null ||
                        candidate.EncodeShapeEvidence == null ||
                        candidate.H1ConstructionBacking?.ImageAdmissionReceipt == null)
                        return false;
                    snapshot = new H1NativePayloadShapesAdmissionSnapshot(candidate,
                        CaptureFields(candidate.GetType(), candidate),
                        CaptureFields(candidate.Bootstrap.GetType(), candidate.Bootstrap));
                    if (!snapshot.Matches(candidate))
                    {
                        snapshot = null;
                        error = "the H1 payload-shape fields changed while the snapshot was captured";
                        return false;
                    }
                    error = string.Empty;
                    return true;
                }
                catch (Exception exception)
                {
                    snapshot = null;
                    error = "the H1 payload-shape snapshot could not be captured: " +
                        exception.GetType().FullName;
                    return false;
                }
            }
        }
    }
}
