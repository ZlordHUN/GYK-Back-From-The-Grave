using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Multiplayer.Persistence;

namespace GraveyardKeeperCoop.Patches
{
    internal static partial class NativeCampaignBootstrapPatches
    {
        [ThreadStatic]
        private static int nativePayloadH1PatchGraphSnapshotIsCurrentNesting;
        private static long nativePayloadH1PatchGraphSnapshotIsCurrentCompletedCalls;
        private static long nativePayloadH1PatchGraphSnapshotIsCurrentElapsedStopwatchTicks;
        private static long nativePayloadH1PinnedGraphCurrentCompletedCalls;
        private static long nativePayloadH1PinnedGraphCurrentElapsedStopwatchTicks;
        // Diagnostics reads of the two H1 patch-graph fence counters. The
        // counters are Interlocked-updated, so they are read the same way.
        internal static void ReadPinnedPatchGraphCurrentCounters(out long calls,
            out long elapsedStopwatchTicks)
        {
            calls = System.Threading.Interlocked.Read(
                ref nativePayloadH1PinnedGraphCurrentCompletedCalls);
            elapsedStopwatchTicks = System.Threading.Interlocked.Read(
                ref nativePayloadH1PinnedGraphCurrentElapsedStopwatchTicks);
        }

        internal static void ReadPatchGraphSnapshotCurrentCounters(out long calls,
            out long elapsedStopwatchTicks)
        {
            calls = System.Threading.Interlocked.Read(
                ref nativePayloadH1PatchGraphSnapshotIsCurrentCompletedCalls);
            elapsedStopwatchTicks = System.Threading.Interlocked.Read(
                ref nativePayloadH1PatchGraphSnapshotIsCurrentElapsedStopwatchTicks);
        }
        private static bool h1InventoryRewriteSupported;
        private static string h1InventoryRewriteFailure;
        private static readonly object NativePayloadH1PatchGraphGate = new object();
        private static string nativePayloadH1PatchGraphFingerprint;
        private static MethodBase[] nativePayloadH1PatchGraphTargets;
        private static Type[] nativePayloadH1NoInitializerTypes;
        private static string nativePayloadH1PatchGraphOwnerId;
        private static NativePayloadH1PatchGraphSnapshot
            nativePayloadH1PatchGraphSnapshot;
#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
        private static int nativePayloadH1RuntimeSnapshotComparisonsForTest;
        internal static int NativePayloadH1RuntimeSnapshotComparisonsForTest =>
            System.Threading.Volatile.Read(
                ref nativePayloadH1RuntimeSnapshotComparisonsForTest);
        internal static void ResetNativePayloadH1RuntimeSnapshotComparisonsForTest() =>
            System.Threading.Interlocked.Exchange(
                ref nativePayloadH1RuntimeSnapshotComparisonsForTest, 0);
#endif

        private sealed class NativePayloadH1PatchGraphSnapshot
        {
            private static readonly string[] Roles =
            {
                "Prefixes", "Postfixes", "Transpilers", "Finalizers",
                "ILManipulators"
            };

            private readonly string ownerId;
            private readonly string fingerprint;
            private readonly MethodBase[] targets;
            private readonly Type[] noInitializerTypes;
            private readonly PatchFingerprintEntry[][][] roleEntries;
            private readonly MethodInfo[][] effectivePrefixOrders;

            internal NativePayloadH1PatchGraphSnapshot(string installedOwnerId,
                string installedFingerprint, MethodBase[] installedTargets,
                Type[] installedNoInitializerTypes,
                PatchFingerprintEntry[][][] installedRoleEntries,
                MethodInfo[][] installedEffectivePrefixOrders)
            {
                ownerId = installedOwnerId;
                fingerprint = installedFingerprint;
                targets = (MethodBase[])installedTargets.Clone();
                noInitializerTypes = (Type[])installedNoInitializerTypes.Clone();
                roleEntries = new PatchFingerprintEntry[installedRoleEntries.Length][][];
                for (int targetIndex = 0; targetIndex < installedRoleEntries.Length;
                    targetIndex++)
                {
                    PatchFingerprintEntry[][] targetRoles =
                        installedRoleEntries[targetIndex];
                    roleEntries[targetIndex] = new PatchFingerprintEntry[targetRoles.Length][];
                    for (int roleIndex = 0; roleIndex < targetRoles.Length; roleIndex++)
                    {
                        PatchFingerprintEntry[] entries = targetRoles[roleIndex];
                        var copied = new PatchFingerprintEntry[entries.Length];
                        for (int entryIndex = 0; entryIndex < entries.Length;
                            entryIndex++)
                        {
                            PatchFingerprintEntry entry = entries[entryIndex];
                            copied[entryIndex] = new PatchFingerprintEntry(entry.Index,
                                entry.Method, entry.Owner, entry.Priority, entry.Before,
                                entry.After);
                        }
                        roleEntries[targetIndex][roleIndex] = copied;
                    }
                }
                effectivePrefixOrders = new MethodInfo[installedEffectivePrefixOrders.Length][];
                for (int targetIndex = 0;
                    targetIndex < installedEffectivePrefixOrders.Length; targetIndex++)
                    effectivePrefixOrders[targetIndex] =
                        (MethodInfo[])installedEffectivePrefixOrders[targetIndex].Clone();
            }

            internal bool IsCurrent(string expectedOwnerId,
                string expectedFingerprint, MethodBase[] expectedTargets,
                Type[] expectedNoInitializerTypes, out string error)
            {
                int priorNesting = nativePayloadH1PatchGraphSnapshotIsCurrentNesting;
                bool outermost = priorNesting == 0;
                long started = outermost ? Stopwatch.GetTimestamp() : 0L;
                nativePayloadH1PatchGraphSnapshotIsCurrentNesting = priorNesting + 1;
                try
                {
                    error = "the exact H1 native callback graph snapshot changed";
                    if (!string.Equals(ownerId, expectedOwnerId, StringComparison.Ordinal) ||
                        !string.Equals(fingerprint, expectedFingerprint,
                            StringComparison.Ordinal) || expectedTargets == null ||
                        expectedNoInitializerTypes == null ||
                        expectedTargets.Length != targets.Length ||
                        expectedNoInitializerTypes.Length != noInitializerTypes.Length ||
                        roleEntries.Length != targets.Length ||
                        effectivePrefixOrders.Length != targets.Length)
                        return false;

                    for (int index = 0; index < targets.Length; index++)
                        if (!ReferenceEquals(expectedTargets[index], targets[index]))
                            return false;
                    for (int index = 0; index < noInitializerTypes.Length; index++)
                        if (!ReferenceEquals(expectedNoInitializerTypes[index],
                                noInitializerTypes[index]) ||
                            noInitializerTypes[index]?.TypeInitializer != null)
                            return false;

                    // The live patch lists are the costly part; inside one
                    // capture step a fresh exact comparison may stand briefly,
                    // and only while the same patch objects are installed.
                    string snapshotTag = expectedOwnerId + "|" + expectedFingerprint;
                    object[] patchShape = NativeBootstrapFenceMemo.IsActive
                        ? CaptureNativePayloadPatchShape(targets)
                        : null;
                    if (NativeBootstrapFenceMemo.IsFresh(this, snapshotTag, patchShape))
                    {
                        error = string.Empty;
                        return true;
                    }
                    try
                    {
                        for (int targetIndex = 0; targetIndex < targets.Length;
                            targetIndex++)
                        {
                            MethodBase target = targets[targetIndex];
                            object patchInfo = Harmony.GetPatchInfo(target);
                            if (roleEntries[targetIndex] == null ||
                                roleEntries[targetIndex].Length != Roles.Length)
                                return false;

                            for (int roleIndex = 0; roleIndex < Roles.Length; roleIndex++)
                            {
                                IEnumerable<object> patchEntries = GetPatchEntries(
                                    patchInfo, Roles[roleIndex]);
                                IList<object> patches = patchEntries == null
                                    ? (IList<object>)Array.Empty<object>()
                                    : patchEntries as IList<object> ??
                                        patchEntries.ToList();
                                if (!HasExactPatchEntryMultiset(
                                        roleEntries[targetIndex][roleIndex], patches))
                                    return false;

                                if (roleIndex == 0)
                                {
                                    var sortedInput = new Patch[patches.Count];
                                    for (int patchIndex = 0; patchIndex < patches.Count;
                                        patchIndex++)
                                    {
                                        if (!(patches[patchIndex] is Patch patch))
                                            return false;
                                        sortedInput[patchIndex] = patch;
                                    }
                                    if (!HasSameCurrentPrefixOrder(target, sortedInput,
                                            effectivePrefixOrders[targetIndex]))
                                        return false;
                                }
                            }
                        }
                    }
                    catch (Exception)
                    {
                        return false;
                    }

                    NativeBootstrapFenceMemo.RecordVerified(this, snapshotTag, patchShape);
                    error = string.Empty;
                    return true;
                }
                finally
                {
                    nativePayloadH1PatchGraphSnapshotIsCurrentNesting = priorNesting;
                    if (outermost)
                    {
                        long elapsed = Stopwatch.GetTimestamp() - started;
                        System.Threading.Interlocked.Increment(
                            ref nativePayloadH1PatchGraphSnapshotIsCurrentCompletedCalls);
                        System.Threading.Interlocked.Add(
                            ref nativePayloadH1PatchGraphSnapshotIsCurrentElapsedStopwatchTicks,
                            elapsed);
                    }
                }
            }

            private static bool HasExactPatchEntryMultiset(
                PatchFingerprintEntry[] expected, IList<object> observed)
            {
                if (expected == null || observed == null ||
                    expected.Length != observed.Count)
                    return false;
                var matched = new bool[expected.Length];
                var observedIndexes = new int[observed.Count];
                for (int index = 0; index < observed.Count; index++)
                {
                    object patch = observed[index];
                    MethodInfo method = ReadPatchMethod(patch);
                    if (method == null ||
                        !TryReadPatchInt(patch, "index", out int patchIndex) ||
                        patchIndex < 0 ||
                        !TryReadPatchInt(patch, "priority", out int priority) ||
                        !TryReadPatchStringArray(patch, "before", out string[] before) ||
                        !TryReadPatchStringArray(patch, "after", out string[] after))
                        return false;
                    for (int previousIndex = 0; previousIndex < index;
                        previousIndex++)
                    {
                        if (observedIndexes[previousIndex] == patchIndex)
                            return false;
                    }
                    observedIndexes[index] = patchIndex;

                    int expectedIndex = -1;
                    for (int candidate = 0; candidate < expected.Length; candidate++)
                    {
                        if (expected[candidate].Index != patchIndex) continue;
                        if (expectedIndex >= 0) return false;
                        expectedIndex = candidate;
                    }
                    if (expectedIndex < 0 || matched[expectedIndex]) return false;
                    PatchFingerprintEntry pinned = expected[expectedIndex];
                    if (!SameMethodIdentity(pinned.Method, method) ||
                        !string.Equals(pinned.Owner, ReadPatchOwner(patch),
                            StringComparison.Ordinal) ||
                        pinned.Priority != priority ||
                        !HasSameStringMultiset(pinned.Before, before) ||
                        !HasSameStringMultiset(pinned.After, after))
                        return false;
                    matched[expectedIndex] = true;
                }
                return true;
            }

            private static bool SameMethodIdentity(MethodInfo left, MethodInfo right)
            {
                if (left == null || right == null) return false;
                return left.MetadataToken == right.MetadataToken &&
                    left.Module.ModuleVersionId == right.Module.ModuleVersionId;
            }

            private static bool HasSameStringMultiset(string[] left, string[] right)
            {
                if (left == null || right == null || left.Length != right.Length)
                    return false;
                for (int index = 0; index < left.Length; index++)
                {
                    int leftCount = 0;
                    int rightCount = 0;
                    for (int candidate = 0; candidate < left.Length; candidate++)
                    {
                        if (string.Equals(left[index], left[candidate],
                                StringComparison.Ordinal)) leftCount++;
                        if (string.Equals(left[index], right[candidate],
                                StringComparison.Ordinal)) rightCount++;
                    }
                    if (leftCount != rightCount) return false;
                }
                return true;
            }

            private static bool HasSameMethodIdentityOrder(MethodInfo[] left,
                MethodInfo[] right)
            {
                if (left == null || right == null || left.Length != right.Length)
                    return false;
                for (int index = 0; index < left.Length; index++)
                    if (!SameMethodIdentity(left[index], right[index])) return false;
                return true;
            }

            private static bool HasSameCurrentPrefixOrder(MethodBase target,
                Patch[] prefixes, MethodInfo[] expectedOrder)
            {
                if (prefixes.Length == 0)
                    return HasSameMethodIdentityOrder(expectedOrder,
                        Array.Empty<MethodInfo>());

                if (prefixes.Length == 1 && prefixes[0] != null &&
                    prefixes[0].GetType() == typeof(Patch) &&
                    TryReadPatchMember(prefixes[0], "before",
                        out object beforeValue) && beforeValue is string[] before &&
                    before.Length == 0 &&
                    TryReadPatchMember(prefixes[0], "after",
                        out object afterValue) && afterValue is string[] after &&
                    after.Length == 0)
                {
                    MethodInfo[] currentOrder =
                    {
                        prefixes[0].GetMethod(target)
                    };
                    return HasSameMethodIdentityOrder(expectedOrder, currentOrder);
                }

                MethodInfo[] sortedOrder = PatchProcessor
                    .GetSortedPatchMethods(target, prefixes).ToArray();
                return HasSameMethodIdentityOrder(expectedOrder, sortedOrder);
            }
        }

        internal static bool TryPinInstalledNativeBootstrapH1PatchGraph(
            NativeBootstrapH1SerializerClosureReceipt closure,
            out string fingerprint, out string ownerId, out string error)
        {
            fingerprint = null;
            ownerId = null;
            if (!IsNativeBootstrapH1PayloadRewriteSupportCurrent(out error) ||
                !NativeBootstrapH1SerializerClosureAdmission.IsCurrent(closure,
                    out error) ||
                !ValidateInstalledNativePayloadGraph(true, closure, out error,
                    out string currentFingerprint, out MethodBase[] targets,
                    out Type[] noInitializerTypes))
                return false;

            MethodInfo anchor = PatchMethod(typeof(NativeCampaignBootstrapPatches),
                "OnNewGame_Prefix");
            NativeCampaignBootstrapIngress.TryResolveSupportedShapes(
                out NativeCampaignBootstrapIngress.NativeShapes bootstrap, out _);
            if (anchor == null || bootstrap?.OnNewGame == null ||
                !TryGetInstalledOwner(bootstrap.OnNewGame, "Prefixes", anchor,
                    out string installedOwnerId))
            {
                error = "the H1 native bootstrap entry prefix has no unique installed owner";
                return false;
            }

            if (!TryBuildNativePayloadH1PatchGraphFingerprint(installedOwnerId,
                    targets, noInitializerTypes, out string snapshotFingerprint,
                    out NativePayloadH1PatchGraphSnapshot graphSnapshot) ||
                !string.Equals(currentFingerprint, snapshotFingerprint,
                    StringComparison.Ordinal))
            {
                error = "the H1 native callback graph could not be copied into its exact typed snapshot";
                return false;
            }

            lock (NativePayloadH1PatchGraphGate)
            {
                if (nativePayloadH1PatchGraphFingerprint == null)
                {
                    nativePayloadH1PatchGraphFingerprint = currentFingerprint;
                    nativePayloadH1PatchGraphTargets =
                        (MethodBase[])targets.Clone();
                    nativePayloadH1NoInitializerTypes =
                        (Type[])noInitializerTypes.Clone();
                    nativePayloadH1PatchGraphOwnerId = installedOwnerId;
                    nativePayloadH1PatchGraphSnapshot = graphSnapshot;
                }
                else if (!string.Equals(nativePayloadH1PatchGraphFingerprint,
                             currentFingerprint, StringComparison.Ordinal) ||
                         !string.Equals(nativePayloadH1PatchGraphOwnerId,
                             installedOwnerId, StringComparison.Ordinal) ||
                         nativePayloadH1PatchGraphSnapshot == null)
                {
                    error = "the installed H1 native callback graph changed after custody was pinned";
                    return false;
                }

                fingerprint = nativePayloadH1PatchGraphFingerprint;
                ownerId = nativePayloadH1PatchGraphOwnerId;
            }

            return IsPinnedNativeBootstrapH1PatchGraphCurrent(closure,
                fingerprint, ownerId, out error);
        }

        internal static bool IsPinnedNativeBootstrapH1PatchGraphCurrent(
            NativeBootstrapH1SerializerClosureReceipt closure,
            string expectedFingerprint, string expectedOwnerId, out string error)
        {
            long started = Stopwatch.GetTimestamp();
            try
            {
                return IsPinnedNativeBootstrapH1PatchGraphCurrentCore(closure,
                    expectedFingerprint, expectedOwnerId, out error);
            }
            finally
            {
                System.Threading.Interlocked.Increment(
                    ref nativePayloadH1PinnedGraphCurrentCompletedCalls);
                System.Threading.Interlocked.Add(
                    ref nativePayloadH1PinnedGraphCurrentElapsedStopwatchTicks,
                    Stopwatch.GetTimestamp() - started);
            }
        }

        private static bool IsPinnedNativeBootstrapH1PatchGraphCurrentCore(
            NativeBootstrapH1SerializerClosureReceipt closure,
            string expectedFingerprint, string expectedOwnerId, out string error)
        {
            MethodBase[] targets;
            Type[] noInitializerTypes;
            lock (NativePayloadH1PatchGraphGate)
            {
                if (nativePayloadH1PatchGraphFingerprint == null ||
                    nativePayloadH1PatchGraphTargets == null ||
                    nativePayloadH1NoInitializerTypes == null ||
                    string.IsNullOrWhiteSpace(expectedFingerprint) ||
                    string.IsNullOrWhiteSpace(expectedOwnerId) ||
                    !string.Equals(nativePayloadH1PatchGraphFingerprint,
                        expectedFingerprint, StringComparison.Ordinal) ||
                    !string.Equals(nativePayloadH1PatchGraphOwnerId,
                        expectedOwnerId, StringComparison.Ordinal))
                {
                    error = "the exact H1 native callback graph has not been pinned to this receipt";
                    return false;
                }
                targets = nativePayloadH1PatchGraphTargets;
                noInitializerTypes = nativePayloadH1NoInitializerTypes;
            }

            // Rebuilding the fingerprint from the live Harmony graph is the costly
            // part; inside one capture step a fresh rebuild may stand briefly,
            // and only while the same patch objects are installed.
            string fingerprintTag = expectedOwnerId + "|" + expectedFingerprint;
            object[] patchShape = NativeBootstrapFenceMemo.IsActive
                ? CaptureNativePayloadPatchShape(targets)
                : null;
            bool fingerprintRecentlyVerified = NativeBootstrapFenceMemo.IsFresh(
                closure, fingerprintTag, patchShape);
            if (!IsNativeBootstrapH1PayloadRewriteSupportCurrent(out error) ||
                !NativeBootstrapH1SerializerClosureAdmission.IsCurrent(closure,
                    out error) || !h1GameSaveConstructorRewriteSupported ||
                !h1InventoryRewriteSupported ||
                (!fingerprintRecentlyVerified &&
                 (!TryBuildNativePayloadH1PatchGraphFingerprint(expectedOwnerId,
                     targets, noInitializerTypes, out string currentFingerprint) ||
                  !string.Equals(expectedFingerprint, currentFingerprint,
                      StringComparison.Ordinal))))
            {
                if (string.IsNullOrEmpty(error))
                    error = "the H1 native callback graph changed after its exact pin";
                return false;
            }
            if (!fingerprintRecentlyVerified)
                NativeBootstrapFenceMemo.RecordVerified(closure, fingerprintTag,
                    patchShape);
            error = string.Empty;
            return true;
        }

        internal static bool IsPinnedNativeBootstrapH1PatchGraphRuntimeCurrent(
            NativeBootstrapH1SerializerClosureReceipt closure,
            string expectedFingerprint, string expectedOwnerId, out string error)
        {
            MethodBase[] targets;
            Type[] noInitializerTypes;
            lock (NativePayloadH1PatchGraphGate)
            {
                if (nativePayloadH1PatchGraphFingerprint == null ||
                    nativePayloadH1PatchGraphTargets == null ||
                    nativePayloadH1NoInitializerTypes == null ||
                    string.IsNullOrWhiteSpace(expectedFingerprint) ||
                    string.IsNullOrWhiteSpace(expectedOwnerId) ||
                    !string.Equals(nativePayloadH1PatchGraphFingerprint,
                        expectedFingerprint, StringComparison.Ordinal) ||
                    !string.Equals(nativePayloadH1PatchGraphOwnerId,
                        expectedOwnerId, StringComparison.Ordinal))
                {
                    error = "the exact H1 native callback graph has not been pinned to this receipt";
                    return false;
                }
                targets = nativePayloadH1PatchGraphTargets;
                noInitializerTypes = nativePayloadH1NoInitializerTypes;
            }

            if (!IsNativeBootstrapH1PayloadRewriteSupportCurrent(out error) ||
                !NativeBootstrapH1SerializerClosureAdmission.IsRuntimeIdentityCurrent(
                    closure, out error) || !h1GameSaveConstructorRewriteSupported ||
                !h1InventoryRewriteSupported ||
                !TryBuildNativePayloadH1PatchGraphFingerprint(expectedOwnerId,
                    targets, noInitializerTypes, out string currentFingerprint) ||
                !string.Equals(expectedFingerprint, currentFingerprint,
                    StringComparison.Ordinal))
            {
                if (string.IsNullOrEmpty(error))
                    error = "the H1 native callback graph changed after its exact pin";
                return false;
            }
            error = string.Empty;
            return true;
        }

        internal static bool IsPinnedNativeBootstrapH1PatchGraphRuntimeSnapshotCurrent(
            NativeBootstrapH1SerializerClosureReceipt closure,
            string expectedFingerprint, string expectedOwnerId, out string error)
        {
            MethodBase[] targets;
            Type[] noInitializerTypes;
            NativePayloadH1PatchGraphSnapshot graphSnapshot;
            lock (NativePayloadH1PatchGraphGate)
            {
                if (nativePayloadH1PatchGraphFingerprint == null ||
                    nativePayloadH1PatchGraphTargets == null ||
                    nativePayloadH1NoInitializerTypes == null ||
                    nativePayloadH1PatchGraphSnapshot == null || closure == null ||
                    string.IsNullOrWhiteSpace(expectedFingerprint) ||
                    string.IsNullOrWhiteSpace(expectedOwnerId) ||
                    !string.Equals(nativePayloadH1PatchGraphFingerprint,
                        expectedFingerprint, StringComparison.Ordinal) ||
                    !string.Equals(nativePayloadH1PatchGraphOwnerId,
                        expectedOwnerId, StringComparison.Ordinal))
                {
                    error = "the exact H1 native callback graph has not been pinned to this receipt";
                    return false;
                }
                targets = nativePayloadH1PatchGraphTargets;
                noInitializerTypes = nativePayloadH1NoInitializerTypes;
                graphSnapshot = nativePayloadH1PatchGraphSnapshot;
            }

#if NATIVE_BOOTSTRAP_H1_INTEGRATION_TEST
            System.Threading.Interlocked.Increment(
                ref nativePayloadH1RuntimeSnapshotComparisonsForTest);
#endif
            if (!IsNativeBootstrapH1PayloadRewriteSupportCurrent(out error) ||
                !h1GameSaveConstructorRewriteSupported ||
                !h1InventoryRewriteSupported ||
                !graphSnapshot.IsCurrent(expectedOwnerId, expectedFingerprint,
                    targets, noInitializerTypes, out error))
            {
                if (string.IsNullOrEmpty(error))
                    error = "the H1 native callback graph changed after its exact typed snapshot pin";
                return false;
            }
            error = string.Empty;
            return true;
        }

        internal static bool TryCreateNativeBootstrapH1ConstructionAdmission(
            NativeBootstrapH1ConstructionBackingEvidence backing,
            NativeBootstrapH1SerializerClosureReceipt serializerClosure,
            string patchGraphFingerprint, string harmonyOwnerId,
            out NativeBootstrapH1ConstructionAdmissionReceipt admission,
            out string error)
        {
            admission = null;
            error = "the exact H1 construction admission could not be composed";
            if (backing == null || serializerClosure == null ||
                string.IsNullOrWhiteSpace(patchGraphFingerprint) ||
                string.IsNullOrWhiteSpace(harmonyOwnerId) ||
                !TryGetNativeH1ConstructionPatchTargets(backing,
                    serializerClosure, out MethodBase[] activeMethods,
                    out _, out _, out MethodBase serializerTarget,
                    out _, out error) ||
                !TryGetNativeH1AdaptedExecutionTargets(serializerTarget,
                    out MethodBase gameSaveConstructor,
                    out MethodBase inventoryInitialization,
                    out MethodBase itemDefaultConstructor,
                    out MethodBase itemStringConstructor,
                    out MethodBase inventorySize,
                    out MethodBase setParam,
                    out MethodBase setResource,
                    out MethodBase setHealth, out error))
                return false;

            MethodBase[] raw = backing.RawBackingMethods?.ToArray();
            if (raw == null || raw.Length != 21 || activeMethods == null ||
                gameSaveConstructor == null || itemDefaultConstructor == null ||
                itemStringConstructor == null || inventorySize == null ||
                setParam == null || setResource == null || setHealth == null ||
                inventoryInitialization == null || serializerTarget == null)
            {
                error = "the exact H1 adapted constructor and inventory callsite identities are incomplete";
                return false;
            }

            MethodBase[] semanticOnly = { raw[0], raw[1], raw[2], raw[3], raw[6] };
            MethodBase[] adaptedTargets =
            {
                gameSaveConstructor,
                itemDefaultConstructor,
                itemStringConstructor,
                inventoryInitialization,
                inventorySize,
                setHealth,
                setParam,
                setResource,
                serializerTarget
            };
            MethodBase[] activeExecutedMethods = activeMethods.Concat(new MethodBase[]
            {
                gameSaveConstructor,
                inventoryInitialization,
                serializerTarget
            }).Distinct().ToArray();
            if (semanticOnly.Any(method => method == null) ||
                semanticOnly.Distinct().Count() != semanticOnly.Length ||
                adaptedTargets.Any(method => method == null) ||
                adaptedTargets.Distinct().Count() != adaptedTargets.Length ||
                activeExecutedMethods.Any(method => semanticOnly.Contains(method)) ||
                activeExecutedMethods.Distinct().Count() != activeExecutedMethods.Length)
            {
                error = "the exact H1 active, semantic, and adapted construction roles overlap or duplicate";
                return false;
            }

            try
            {
                admission = new NativeBootstrapH1ConstructionAdmissionReceipt(
                    backing, activeExecutedMethods, semanticOnly, adaptedTargets,
                    patchGraphFingerprint, harmonyOwnerId);
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                admission = null;
                error = "the immutable H1 construction receipt could not be retained: " +
                    exception.GetType().Name;
                return false;
            }
        }

        internal static bool TryPrepareNativeBootstrapH1Shapes(out string error)
        {
            if (!NativeCampaignBootstrapCoordinator.TryResolveNativePayloadH1Shapes(
                    out _, out _, out _, out error))
                return false;
            return true;
        }

        internal static void MarkNativeBootstrapH1InventoryRewrite(
            bool supported, string error)
        {
            h1InventoryRewriteSupported = supported;
            h1InventoryRewriteFailure = supported ? null : error;
        }

        private static bool TryInsertH1InventoryLogFence(
            IList<CodeInstruction> original, MethodInfo fence,
            out IList<CodeInstruction> rewritten, out string error)
        {
            rewritten = original;
            error = "the exact InitPlayersInventory diagnostic boundary changed";
            MethodInfo log = typeof(UnityEngine.Debug).GetMethod("Log", Members,
                null, new[] { typeof(object) }, null);
            if (original == null || log == null || fence == null ||
                !fence.IsStatic || fence.ReturnType != typeof(void) ||
                fence.GetParameters().Length != 0)
                return false;
            int[] matches = Enumerable.Range(0, original.Count)
                .Where(index => IsCallTo(original[index], log)).ToArray();
            if (matches.Length != 1) return false;

            var result = original.Select(instruction =>
                new CodeInstruction(instruction)).ToList();
            result.Insert(matches[0] + 1,
                new CodeInstruction(OpCodes.Call, fence));
            rewritten = result;
            error = string.Empty;
            return true;
        }

        private static bool TryReplaceAllExact(IList<CodeInstruction> original,
            Func<CodeInstruction, bool> predicate, int requiredCount,
            MethodInfo replacement, OpCode replacementOpcode,
            out IList<CodeInstruction> rewritten)
        {
            rewritten = original;
            if (original == null || predicate == null || requiredCount < 1 ||
                replacement == null)
                return false;
            int[] matches = Enumerable.Range(0, original.Count)
                .Where(index => predicate(original[index])).ToArray();
            if (matches.Length != requiredCount) return false;
            var result = original.Select(instruction =>
                new CodeInstruction(instruction)).ToList();
            foreach (int index in matches)
            {
                CodeInstruction prior = result[index];
                var call = new CodeInstruction(replacementOpcode, replacement);
                call.labels.AddRange(prior.labels);
                call.blocks.AddRange(prior.blocks);
                result[index] = call;
            }
            rewritten = result;
            return true;
        }

        [HarmonyPatch]
        private static class H1GameSaveConstructorPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                ConstructorInfo constructor = typeof(GameSave).GetConstructor(
                    Members, null, Type.EmptyTypes, null);
                if (constructor != null) yield return constructor;
            }

            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(
                IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
            {
                IList<CodeInstruction> original = instructions?.ToList();
                ConstructorInfo itemConstructor = typeof(Item).GetConstructor(
                    Members, null, Type.EmptyTypes, null);
                MethodInfo adapter = CoordinatorMethod(nameof(
                    NativeCampaignBootstrapCoordinator.CreateNativeBootstrapH1EmptyInventory));
                if (original == null || itemConstructor == null || adapter == null ||
                    !TryPrepareNativeBootstrapH1Shapes(out _) ||
                    !Equals(__originalMethod, typeof(GameSave).GetConstructor(
                        Members, null, Type.EmptyTypes, null)) ||
                    !TryReplaceExact(original, instruction =>
                            instruction.opcode == OpCodes.Newobj &&
                            Equals(instruction.operand, itemConstructor), adapter,
                        OpCodes.Call, out IList<CodeInstruction> rewritten))
                {
                    MarkNativeBootstrapH1GameSaveConstructorRewrite(false);
                    return original ?? Enumerable.Empty<CodeInstruction>();
                }
                MarkNativeBootstrapH1GameSaveConstructorRewrite(true);
                return rewritten;
            }
        }

        private static bool h1GameSaveConstructorRewriteSupported;

        private static void MarkNativeBootstrapH1GameSaveConstructorRewrite(
            bool supported) => h1GameSaveConstructorRewriteSupported = supported;
    }
}
