using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using GraveyardKeeperCoop.Multiplayer;

namespace GraveyardKeeperCoop.Multiplayer.Persistence
{
    /// <summary>
    /// Runs the one fixed, detached H1 initial-root decode recipe. The
    /// serializer closure receipt is backing/identity evidence only; callers
    /// must supply an owner fence that admits the active H1 graph and exact
    /// private fixture. This helper grants no live, Attempt, install, or world
    /// mutation authority.
    /// </summary>
    internal static class NativeBootstrapH1PrivateSerializerProbe
    {
        private const int ExpectedRecipeCount = 32;
        private const int DeserializeInternalToken = 0x06000156;
        private const string DeserializeInternalName = "DeserializeInternal";
        private const string SerializerDataName = "SmartSerializer+SerializerData";

        internal static long ProfileContentEqualsCallCount;
        internal static long ProfileContentEqualsElapsedTicks;

#if NATIVE_BOOTSTRAP_H1_PROFILE_TOPOLOGY_TESTS
        internal static Action<string, NativeSaveBinaryPreflight.Profile,
            NativeSaveBinaryPreflight.Profile,
            NativeSaveBinaryPreflight.TypeShape,
            NativeSaveBinaryPreflight.TypeShape,
            NativeSaveBinaryPreflight.FieldShape,
            NativeSaveBinaryPreflight.FieldShape>
            ProfileTopologyConstructionForTest;

        private static void NotifyProfileTopologyConstructionForTest(
            string stage, NativeSaveBinaryPreflight.Profile leftProfile,
            NativeSaveBinaryPreflight.Profile rightProfile,
            NativeSaveBinaryPreflight.TypeShape leftShape,
            NativeSaveBinaryPreflight.TypeShape rightShape,
            NativeSaveBinaryPreflight.FieldShape leftField,
            NativeSaveBinaryPreflight.FieldShape rightField)
        {
            ProfileTopologyConstructionForTest?.Invoke(stage, leftProfile,
                rightProfile, leftShape, rightShape, leftField, rightField);
        }
#endif

        [ThreadStatic]
        private static Dictionary<NativeSaveBinaryPreflight.TypeShape,
            NativeSaveBinaryPreflight.TypeShape> profileShapeComparisonScratch;

        [ThreadStatic]
        private static Dictionary<NativeSaveBinaryPreflight.FieldShape,
            NativeSaveBinaryPreflight.FieldShape> profileFieldComparisonScratch;

        [ThreadStatic]
        private static bool profileComparisonScratchInUse;

        [ThreadStatic]
        private static ProbeFrame currentFrame;

        private static int probeActive;

        private enum ProbeStage
        {
            Preparing,
            Armed,
            Decoding,
            Returned,
            Failed,
            Cleaned
        }

        private sealed class ProbeFrame
        {
            internal readonly int ThreadId;
            internal readonly byte[] ExactFrame;
            internal readonly byte[] FrameDigest;
            internal readonly MemoryStream Stream;
            internal readonly Type[] Recipe;
            internal readonly Func<GameSave> RootFactory;
            internal readonly Func<Item> ItemFactory;
            internal readonly MethodInfo RootFactoryMethod;
            internal readonly MethodInfo ItemFactoryMethod;

            internal ProbeStage Stage;
            internal int NextSlot;
            internal int InProgressSlot = -1;
            internal Type InProgressType;
            internal MethodInfo ClaimedFactoryMethod;
            internal Type ClaimedFactoryType;
            internal bool FactoryClaimConsumed;
            internal object SerializerData;
            internal bool HasSerializerData;
            internal bool DispatchFailed;

            internal ProbeFrame(byte[] exactFrame, byte[] frameDigest,
                MemoryStream stream, Type[] recipe, Func<GameSave> rootFactory,
                Func<Item> itemFactory)
            {
                ThreadId = Thread.CurrentThread.ManagedThreadId;
                ExactFrame = exactFrame;
                FrameDigest = frameDigest;
                Stream = stream;
                Recipe = recipe;
                RootFactory = rootFactory;
                ItemFactory = itemFactory;
                RootFactoryMethod = rootFactory.Method;
                ItemFactoryMethod = itemFactory.Method;
                Stage = ProbeStage.Preparing;
            }
        }

        private sealed class ProbeRefusalException : InvalidOperationException
        {
            internal ProbeRefusalException(string message) : base(message) { }
        }

        // Receipt-local topology only: mutable scalar values are deliberately
        // not cached. Each ScannerProfileIdentity read compares the current
        // values on both graphs and falls back to ProfileContentEquals when
        // the captured collection/edge topology no longer matches.
        private sealed class ProfileTopologyPlan
        {
            internal readonly NativeSaveBinaryPreflight.Profile LeftProfile;
            internal readonly NativeSaveBinaryPreflight.Profile RightProfile;
            internal readonly NativeSaveBinaryPreflight.TypeShape LeftRoot;
            internal readonly NativeSaveBinaryPreflight.TypeShape RightRoot;
            internal readonly ShapeTopology[] Shapes;
            internal readonly FieldTopology[] Fields;

            internal ProfileTopologyPlan(
                NativeSaveBinaryPreflight.Profile leftProfile,
                NativeSaveBinaryPreflight.Profile rightProfile,
                NativeSaveBinaryPreflight.TypeShape leftRoot,
                NativeSaveBinaryPreflight.TypeShape rightRoot,
                ShapeTopology[] shapes, FieldTopology[] fields)
            {
                LeftProfile = leftProfile;
                RightProfile = rightProfile;
                LeftRoot = leftRoot;
                RightRoot = rightRoot;
                Shapes = shapes;
                Fields = fields;
            }
        }

        private sealed class ShapeTopology
        {
            internal NativeSaveBinaryPreflight.TypeShape Left;
            internal NativeSaveBinaryPreflight.TypeShape Right;
            internal Dictionary<int, NativeSaveBinaryPreflight.FieldShape>
                LeftFields;
            internal Dictionary<int, NativeSaveBinaryPreflight.FieldShape>
                RightFields;
            internal HashSet<int> LeftOptionalHashes;
            internal HashSet<int> RightOptionalHashes;
            internal int[] LeftKeys;
            internal int[] RightKeys;
            internal NativeSaveBinaryPreflight.FieldShape[] LeftValues;
            internal NativeSaveBinaryPreflight.FieldShape[] RightValues;
            internal int[] LeftOptionalValues;
            internal int[] RightOptionalValues;
        }

        private sealed class FieldTopology
        {
            internal NativeSaveBinaryPreflight.FieldShape Left;
            internal NativeSaveBinaryPreflight.FieldShape Right;
            internal NativeSaveBinaryPreflight.TypeShape LeftRecord;
            internal NativeSaveBinaryPreflight.TypeShape RightRecord;
            internal NativeSaveBinaryPreflight.FieldShape LeftElement;
            internal NativeSaveBinaryPreflight.FieldShape RightElement;
            internal NativeSaveBinaryPreflight.TypeShape LeftJsonObject;
            internal NativeSaveBinaryPreflight.TypeShape RightJsonObject;
        }

        private sealed class ProfileTopologyBuilder
        {
            internal readonly Dictionary<NativeSaveBinaryPreflight.TypeShape,
                NativeSaveBinaryPreflight.TypeShape> Shapes =
                    new Dictionary<NativeSaveBinaryPreflight.TypeShape,
                        NativeSaveBinaryPreflight.TypeShape>();
            internal readonly Dictionary<NativeSaveBinaryPreflight.FieldShape,
                NativeSaveBinaryPreflight.FieldShape> Fields =
                    new Dictionary<NativeSaveBinaryPreflight.FieldShape,
                        NativeSaveBinaryPreflight.FieldShape>();
            internal readonly List<ShapeTopology> ShapeTopology =
                new List<ShapeTopology>();
            internal readonly List<FieldTopology> FieldTopology =
                new List<FieldTopology>();
            internal int Budget = 8192;
        }

        /// <summary>
        /// Immutable evidence that this helper scanned and decoded one exact
        /// private frame through all 32 fixed allocation slots. It is not
        /// fixture provenance, active-patch admission, executable authority,
        /// or permission to mutate a save/world.
        /// </summary>
        internal sealed class ProbeReceipt
        {
            private readonly byte[] exactFrameDigest;
            private readonly NativeSaveBinaryPreflight.Profile
                scannerProfileIdentity;
            private readonly NativeSaveBinaryPreflight.Profile
                scannerProfileSnapshot;
            private readonly ProfileTopologyPlan scannerProfileTopology;

            // Preserve the caller's profile identity for the aggregate owner,
            // but do not report that identity as current after its mutable
            // contents drift from the exact private snapshot that was scanned.
            internal NativeSaveBinaryPreflight.Profile ScannerProfileIdentity =>
                ScannerProfileIdentityContentEquals(scannerProfileIdentity,
                    scannerProfileSnapshot, scannerProfileTopology)
                    ? scannerProfileIdentity : null;
            internal NativeBootstrapH1SerializerClosureReceipt SerializerClosure { get; }
            internal GameSave DecodedRoot { get; }
            internal int ExactFrameLength { get; }
            internal int CompletedRecipeSlots { get; }
            internal int DecodeThreadId { get; }
            internal string ExactFrameSha256 => ToHex(exactFrameDigest);

            /// <summary>
            /// Compares a caller's candidate scanner to the bounded private
            /// snapshot validated by this receipt. The mutable source profile
            /// is never exposed as the evidence to compare against.
            /// </summary>
            internal bool MatchesScannerProfile(
                NativeSaveBinaryPreflight.Profile candidate)
            {
                return ProfileContentEquals(candidate, scannerProfileSnapshot);
            }

            internal ProbeReceipt(byte[] frameDigest, int frameLength,
                NativeSaveBinaryPreflight.Profile scannerProfile,
                NativeSaveBinaryPreflight.Profile validatedScannerProfile,
                NativeBootstrapH1SerializerClosureReceipt closure,
                GameSave decodedRoot, int recipeSlots, int threadId)
            {
                exactFrameDigest = (byte[])(frameDigest ??
                    throw new ArgumentNullException(nameof(frameDigest))).Clone();
                ExactFrameLength = frameLength;
                scannerProfileIdentity = scannerProfile ??
                    throw new ArgumentNullException(nameof(scannerProfile));
                scannerProfileSnapshot = validatedScannerProfile ??
                    throw new ArgumentNullException(nameof(validatedScannerProfile));
                scannerProfileTopology = TryBuildProfileTopologyPlan(
                    scannerProfileIdentity, scannerProfileSnapshot);
                SerializerClosure = closure ??
                    throw new ArgumentNullException(nameof(closure));
                DecodedRoot = decodedRoot ??
                    throw new ArgumentNullException(nameof(decodedRoot));
                CompletedRecipeSlots = recipeSlots;
                DecodeThreadId = threadId;
            }

            private static string ToHex(byte[] bytes)
            {
                if (bytes == null) return string.Empty;
                char[] result = new char[bytes.Length * 2];
                const string digits = "0123456789ABCDEF";
                for (int index = 0; index < bytes.Length; index++)
                {
                    result[index * 2] = digits[bytes[index] >> 4];
                    result[index * 2 + 1] = digits[bytes[index] & 0x0F];
                }
                return new string(result);
            }
        }

        /// <summary>
        /// Performs a bounded decode of the private, fixed initial GameSave
        /// frame. The frame is cloned and scanned before the owner fence and
        /// before any native serializer or object constructor can run. The
        /// owner fence is called only before the recipe is armed and after all
        /// TLS/stream cleanup.
        /// </summary>
        internal static bool TryDeserializeFixedInitialRoot(byte[] exactFrame,
            NativeSaveBinaryPreflight.Profile scannerProfile,
            NativeBootstrapH1SerializerClosureReceipt closure,
            Func<bool> ownerFence, Func<GameSave> rootFactory,
            Func<Item> itemFactory, out GameSave decoded, out string error)
        {
            return TryDeserializeFixedInitialRoot(exactFrame, scannerProfile,
                closure, ownerFence, rootFactory, itemFactory, out decoded,
                out ProbeReceipt ignored, out error);
        }

        /// <summary>
        /// Receipt-producing overload for the aggregate owner. The receipt is
        /// descriptive only and must be bound by that owner to its actual
        /// privately produced/scanned fixture and current Attempt.
        /// </summary>
        internal static bool TryDeserializeFixedInitialRoot(byte[] exactFrame,
            NativeSaveBinaryPreflight.Profile scannerProfile,
            NativeBootstrapH1SerializerClosureReceipt closure,
            Func<bool> ownerFence, Func<GameSave> rootFactory,
            Func<Item> itemFactory, out GameSave decoded,
            out ProbeReceipt receipt, out string error)
        {
            decoded = null;
            receipt = null;
            error = "the fixed H1 private serializer probe was not admitted";
            if (ownerFence == null || rootFactory == null || itemFactory == null)
            {
                error = "the fixed H1 private serializer probe is missing a required owner or factory fence";
                return false;
            }
            if (Interlocked.CompareExchange(ref probeActive, 1, 0) != 0)
            {
                error = "another fixed H1 private serializer probe is active";
                return false;
            }

            ProbeFrame frame = null;
            bool armed = false;
            bool decodeSucceeded = false;
            string failure = null;
            try
            {
                if (currentFrame != null)
                {
                    error = "a nested fixed H1 private serializer probe is not permitted";
                    return false;
                }
                if (exactFrame == null || exactFrame.Length <
                        NativeSaveBinaryPreflight.HeaderBytes + sizeof(int) ||
                    exactFrame.Length > NativeSaveBinaryPreflight.MaxBytes)
                {
                    error = "the fixed H1 private serializer frame is absent or outside its size bound";
                    return false;
                }
                if (!IsFactory(rootFactory, typeof(GameSave)) ||
                    !IsFactory(itemFactory, typeof(Item)))
                {
                    error = "the fixed H1 private serializer factories must be exact static zero-argument factories";
                    return false;
                }
                if (!NativeBootstrapH1SerializerClosureAdmission.IsCurrent(
                        closure, out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the retained H1 serializer backing/identity receipt is stale";
                    return false;
                }

                byte[] pinnedFrame = (byte[])exactFrame.Clone();
                if (!TryCloneScannerProfile(scannerProfile,
                        out NativeSaveBinaryPreflight.Profile pinnedProfile,
                        out error) || pinnedProfile == null ||
                    pinnedProfile.Root == null ||
                    !string.Equals(pinnedProfile.Root.Name,
                        NativeSaveIngressSchema.CanonicalTypeName(typeof(GameSave)),
                        StringComparison.Ordinal))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the fixed H1 scanner profile is not rooted at the exact GameSave type";
                    return false;
                }
                if (!ProfileContentEquals(scannerProfile, pinnedProfile))
                {
                    error = "the fixed H1 scanner profile changed while its private snapshot was created";
                    return false;
                }
                if (!NativeSaveBinaryPreflight.TryValidate(pinnedFrame,
                        pinnedProfile, out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the private fixed H1 frame failed its closed scanner profile";
                    return false;
                }

                if (!TryCallOwnerFence(ownerFence, out error)) return false;
                if (!ProfileContentEquals(scannerProfile, pinnedProfile))
                {
                    error = "the caller's H1 scanner profile changed during the pre-decode owner fence";
                    return false;
                }
                // The caller's fence can run arbitrary owner-currentness
                // checks. Recheck backing identity after it and immediately
                // before arming, without calling the owner while armed.
                if (!NativeBootstrapH1SerializerClosureAdmission.IsCurrent(
                        closure, out error))
                {
                    if (string.IsNullOrEmpty(error))
                        error = "the retained H1 serializer backing/identity receipt changed before decode";
                    return false;
                }

                Type[] recipe = BuildFixedRecipe();
                if (recipe == null || recipe.Length != ExpectedRecipeCount ||
                    recipe[0] != typeof(GameSave) || recipe[1] != typeof(Item))
                {
                    error = "the installed fixed H1 serializer recipe could not be resolved exactly";
                    return false;
                }

                byte[] digest = ComputeSha256(pinnedFrame);
                var stream = new MemoryStream(pinnedFrame, writable: false);
                frame = new ProbeFrame(pinnedFrame, digest, stream, recipe,
                    rootFactory, itemFactory);
                frame.Stage = ProbeStage.Armed;
                currentFrame = frame;
                armed = true;

                try
                {
                    frame.Stage = ProbeStage.Decoding;
                    GameSave candidate = SmartSerializer.Deserialize<GameSave>(stream);
                    if (candidate == null || candidate.GetType() != typeof(GameSave) ||
                        frame.DispatchFailed || frame.NextSlot != ExpectedRecipeCount ||
                        frame.InProgressSlot != -1 || frame.FactoryClaimConsumed ||
                        !BytesEqual(frame.FrameDigest, ComputeSha256(frame.ExactFrame)))
                    {
                        throw new ProbeRefusalException(
                            "the fixed H1 decode did not consume its exact root and 32-slot recipe");
                    }
                    decoded = candidate;
                    frame.Stage = ProbeStage.Returned;
                    decodeSucceeded = true;
                }
                catch (Exception exception)
                {
                    frame.Stage = ProbeStage.Failed;
                    failure = "the fixed H1 private serializer decode refused safely: " +
                        exception.GetType().FullName;
                }
                finally
                {
                    // This is the only path that retires an armed recipe. The
                    // frame is gone before any post-decode owner callback.
                    currentFrame = null;
                    frame.Stage = ProbeStage.Cleaned;
                    frame.ClaimedFactoryMethod = null;
                    frame.ClaimedFactoryType = null;
                    frame.FactoryClaimConsumed = false;
                    frame.InProgressType = null;
                    frame.SerializerData = null;
                    frame.Stream.Dispose();
                }

                if (!TryCallOwnerFence(ownerFence, out error))
                {
                    decoded = null;
                    return false;
                }
                if (!ProfileContentEquals(scannerProfile, pinnedProfile))
                {
                    decoded = null;
                    error = "the caller's H1 scanner profile changed during the post-decode owner fence";
                    return false;
                }
                if (!NativeBootstrapH1SerializerClosureAdmission.IsCurrent(
                        closure, out error))
                {
                    decoded = null;
                    if (string.IsNullOrEmpty(error))
                        error = "the retained H1 serializer backing/identity receipt changed during decode";
                    return false;
                }
                if (!decodeSucceeded)
                {
                    decoded = null;
                    error = string.IsNullOrEmpty(failure)
                        ? "the fixed H1 private serializer decode was refused"
                        : failure;
                    return false;
                }

                error = string.Empty;
                receipt = new ProbeReceipt(frame.FrameDigest,
                    frame.ExactFrame.Length, scannerProfile, pinnedProfile,
                    closure, decoded, frame.NextSlot, frame.ThreadId);
                return true;
            }
            catch (Exception exception)
            {
                decoded = null;
                receipt = null;
                error = "the fixed H1 private serializer probe failed safely: " +
                    exception.GetType().FullName;
                return false;
            }
            finally
            {
                if (armed)
                {
                    currentFrame = null;
                    if (frame != null && frame.Stage != ProbeStage.Cleaned)
                    {
                        frame.Stage = ProbeStage.Cleaned;
                        frame.ClaimedFactoryMethod = null;
                        frame.ClaimedFactoryType = null;
                        frame.FactoryClaimConsumed = false;
                        frame.InProgressType = null;
                        frame.SerializerData = null;
                        try { frame.Stream.Dispose(); }
                        catch (Exception) { }
                    }
                }
                Volatile.Write(ref probeActive, 0);
            }
        }

        /// <summary>
        /// Consumes the exact one-shot factory claim reserved by the active
        /// serializer dispatch. Production static factories call this as their
        /// first statement; an ambient owner/probe callback alone cannot use
        /// the factory.
        /// </summary>
        internal static bool TryConsumeFactoryDispatchClaim(MethodInfo caller,
            Type exactReturnType)
        {
            ProbeFrame frame = currentFrame;
            if (frame == null || caller == null || exactReturnType == null ||
                frame.Stage != ProbeStage.Decoding ||
                frame.ThreadId != Thread.CurrentThread.ManagedThreadId ||
                frame.InProgressSlot < 0 || frame.InProgressSlot > 1 ||
                frame.InProgressSlot != frame.NextSlot ||
                frame.FactoryClaimConsumed ||
                frame.ClaimedFactoryMethod == null ||
                frame.ClaimedFactoryType == null ||
                exactReturnType != frame.ClaimedFactoryType ||
                !SameMethodIdentity(caller, frame.ClaimedFactoryMethod))
                return false;

            frame.FactoryClaimConsumed = true;
            return true;
        }

        /// <summary>
        /// Passively returns the exact serializer target, helper-owned
        /// transpiler, and replacement dispatcher for the aggregate Harmony
        /// graph to pin. This method does not install or alter a patch.
        /// </summary>
        internal static bool TryGetAdapterPatchMethods(
            NativeBootstrapH1SerializerClosureReceipt closure,
            out MethodBase target, out MethodInfo transpiler,
            out string error)
        {
            target = null;
            transpiler = null;
            error = "the exact H1 serializer Activator adapter is unavailable";
            if (currentFrame != null)
            {
                error = "the serializer adapter identities cannot be inspected during an armed probe";
                return false;
            }
            if (!NativeBootstrapH1SerializerClosureAdmission.IsCurrent(
                    closure, out error))
                return false;

            MethodBase exactTarget = null;
            IReadOnlyList<MethodBase> methods = closure.FirstPassMethods;
            for (int index = 0; index < methods.Count; index++)
            {
                MethodBase candidate = methods[index];
                try
                {
                    if (candidate.MetadataToken != DeserializeInternalToken) continue;
                    if (exactTarget != null)
                    {
                        error = "the H1 serializer closure has a duplicate DeserializeInternal identity";
                        return false;
                    }
                    exactTarget = candidate;
                }
                catch (Exception)
                {
                    error = "the H1 serializer adapter target identity could not be inspected";
                    return false;
                }
            }

            if (!IsExactDeserializeTarget(exactTarget))
            {
                error = "the H1 serializer closure does not contain the exact installed Activator-edge target";
                return false;
            }

            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            MethodInfo exactTranspiler = typeof(AdapterPatch).GetMethod(
                nameof(AdapterPatch.Transpiler), flags);
            MethodInfo exactDispatcher = typeof(NativeBootstrapH1PrivateSerializerProbe)
                .GetMethod(nameof(DispatchActivatorCreateInstance), flags);
            if (exactTranspiler == null || exactDispatcher == null ||
                exactTranspiler.ReturnType != typeof(IEnumerable<CodeInstruction>) ||
                exactDispatcher.ReturnType != typeof(object))
            {
                error = "the H1 serializer adapter methods do not match their exact helper identities";
                return false;
            }

            target = exactTarget;
            transpiler = exactTranspiler;
            error = string.Empty;
            return true;
        }

        private static object DispatchActivatorCreateInstance(Type type,
            object readerObject, object serializerData)
        {
            ProbeFrame frame = currentFrame;
            if (frame == null)
                return Activator.CreateInstance(type);

            try
            {
                if (frame.Stage != ProbeStage.Decoding ||
                    frame.ThreadId != Thread.CurrentThread.ManagedThreadId ||
                    frame.InProgressSlot != -1 || frame.DispatchFailed ||
                    type == null || readerObject == null || serializerData == null)
                    throw new ProbeRefusalException(
                        "the active fixed H1 serializer recipe is stale, nested, or malformed");

                var reader = readerObject as BinaryReader;
                if (reader == null || !ReferenceEquals(reader.BaseStream, frame.Stream) ||
                    frame.Stream.Length != frame.ExactFrame.Length)
                    throw new ProbeRefusalException(
                        "the active fixed H1 serializer recipe crossed its exact stream boundary");

                if (frame.HasSerializerData)
                {
                    if (!ReferenceEquals(frame.SerializerData, serializerData))
                        throw new ProbeRefusalException(
                            "the active fixed H1 serializer recipe crossed serializer-data state");
                }
                else
                {
                    if (frame.NextSlot != 0)
                        throw new ProbeRefusalException(
                            "the fixed H1 serializer recipe did not begin at its root slot");
                    frame.SerializerData = serializerData;
                    frame.HasSerializerData = true;
                }

                if (frame.NextSlot < 0 || frame.NextSlot >= frame.Recipe.Length ||
                    frame.Recipe[frame.NextSlot] != type)
                    throw new ProbeRefusalException(
                        "the fixed H1 serializer allocation type or order differs from its recipe");

                int slot = frame.NextSlot;
                frame.InProgressSlot = slot;
                frame.InProgressType = type;
                frame.FactoryClaimConsumed = false;
                object value;
                if (slot == 0)
                {
                    frame.ClaimedFactoryMethod = frame.RootFactoryMethod;
                    frame.ClaimedFactoryType = typeof(GameSave);
                    value = frame.RootFactory();
                    if (!frame.FactoryClaimConsumed)
                        throw new ProbeRefusalException(
                            "the fixed H1 root factory did not consume its one-shot dispatch claim");
                }
                else if (slot == 1)
                {
                    frame.ClaimedFactoryMethod = frame.ItemFactoryMethod;
                    frame.ClaimedFactoryType = typeof(Item);
                    value = frame.ItemFactory();
                    if (!frame.FactoryClaimConsumed)
                        throw new ProbeRefusalException(
                            "the fixed H1 Item factory did not consume its one-shot dispatch claim");
                }
                else
                {
                    value = Activator.CreateInstance(type);
                }

                if (value == null || value.GetType() != type)
                    throw new ProbeRefusalException(
                        "the fixed H1 serializer recipe returned a non-exact object type");

                frame.NextSlot = slot + 1;
                frame.InProgressSlot = -1;
                frame.InProgressType = null;
                frame.ClaimedFactoryMethod = null;
                frame.ClaimedFactoryType = null;
                frame.FactoryClaimConsumed = false;
                return value;
            }
            catch
            {
                frame.DispatchFailed = true;
                frame.InProgressSlot = -1;
                frame.InProgressType = null;
                frame.ClaimedFactoryMethod = null;
                frame.ClaimedFactoryType = null;
                frame.FactoryClaimConsumed = false;
                throw;
            }
        }

        private static Type[] BuildFixedRecipe()
        {
            return new[]
            {
                typeof(GameSave),
                typeof(Item),
                typeof(SmartExpression),
                typeof(SmartExpression),
                typeof(ItemDefinition.EquipmentType),
                typeof(GameRes),
                typeof(QuestSystem),
                typeof(AchievementsSystem),
                typeof(SerializableGameMap),
                typeof(CraftsInventory),
                typeof(CraftDefinition.CraftType),
                typeof(CraftsInventory),
                typeof(CraftDefinition.CraftType),
                typeof(SavedDungeonsList),
                typeof(SavedWorkersList),
                typeof(PlayersTavernEngine),
                typeof(DLCRefugees.RefugeeCampData),
                typeof(DLCRefugees.RefugeeCampMusic),
                typeof(DLCRefugees.RefugeeCampMusicAlarich),
                typeof(DLCRefugees.RefugeeInfo),
                typeof(DLCRefugees.RefugeeInfo),
                typeof(DLCRefugees.RefugeeInfo),
                typeof(DLCRefugees.RefugeeInfo),
                typeof(DLCRefugees.RefugeeInfo),
                typeof(DLCRefugees.RefugeeInfo),
                typeof(DLCRefugees.RefugeeInfo),
                typeof(DLCRefugees.RefugeeInfo),
                typeof(DLCRefugees.RefugeeInfo),
                typeof(DLCRefugees.RefugeeInfo),
                typeof(DLCRefugees.RefugeeInfo),
                typeof(GameLogics),
                typeof(KnownNPCList)
            };
        }

        private static bool IsFactory<T>(Func<T> factory, Type exactType)
        {
            if (factory == null || exactType == null)
                return false;
            try
            {
                Delegate[] invocationList = factory.GetInvocationList();
                if (factory.Target != null || invocationList == null ||
                    invocationList.Length != 1 || invocationList[0] == null ||
                    invocationList[0].Target != null)
                    return false;

                MethodInfo method = invocationList[0].Method;
                if (method == null || !SameMethodIdentity(method, factory.Method) ||
                    !method.IsStatic || method.IsGenericMethod ||
                    method.ContainsGenericParameters ||
                    method.ReturnType != exactType)
                    return false;
                ParameterInfo[] parameters = method.GetParameters();
                return parameters != null && parameters.Length == 0;
            }
            catch (Exception) { return false; }
        }

        private static bool ProfileContentEquals(
            NativeSaveBinaryPreflight.Profile left,
            NativeSaveBinaryPreflight.Profile right)
        {
            return ProfileContentEqualsWithTopology(left, right, null);
        }

        private static bool ScannerProfileIdentityContentEquals(
            NativeSaveBinaryPreflight.Profile left,
            NativeSaveBinaryPreflight.Profile right,
            ProfileTopologyPlan topology)
        {
            return ProfileContentEqualsWithTopology(left, right, topology);
        }

        private static bool ProfileContentEqualsWithTopology(
            NativeSaveBinaryPreflight.Profile left,
            NativeSaveBinaryPreflight.Profile right,
            ProfileTopologyPlan topology)
        {
            long startedTimestamp = Stopwatch.GetTimestamp();
            Dictionary<NativeSaveBinaryPreflight.TypeShape,
                NativeSaveBinaryPreflight.TypeShape> shapes = null;
            Dictionary<NativeSaveBinaryPreflight.FieldShape,
                NativeSaveBinaryPreflight.FieldShape> fields = null;
            bool ownsThreadScratch = false;
            try
            {
                // A nested comparison must keep the established generic TLS
                // behavior. The fast path owns no shared scratch, but skipping
                // it here ensures callbacks still enter the same reentry path.
                if (topology != null && !profileComparisonScratchInUse)
                {
                    bool topologyCurrent = false;
                    try
                    {
                        topologyCurrent = ProfileTopologyMatches(topology,
                            left, right);
                    }
                    catch (Exception)
                    {
                        // A live walk that throws is a refusal, matching the
                        // generic comparator's concurrent-mutation behavior.
                        return false;
                    }
                    if (topologyCurrent) return true;
                }

                if (left == null || right == null || left.Strings == null ||
                    right.Strings == null || left.Root == null || right.Root == null ||
                    left.HeaderToken == null || right.HeaderToken == null ||
                    left.HeaderToken.Length > NativeSaveBinaryPreflight.HeaderBytes ||
                    right.HeaderToken.Length > NativeSaveBinaryPreflight.HeaderBytes ||
                    left.Enums != right.Enums ||
                    !BytesEqual(left.HeaderToken, right.HeaderToken) ||
                    left.Strings.TableLayout != right.Strings.TableLayout ||
                    left.Strings.RawLayout != right.Strings.RawLayout ||
                    left.Strings.TableXorLowCharacters !=
                        right.Strings.TableXorLowCharacters ||
                    left.Strings.RawXorLowCharacters !=
                        right.Strings.RawXorLowCharacters ||
                    left.Strings.CharacterLayout != right.Strings.CharacterLayout ||
                    left.Strings.XorCharacter != right.Strings.XorCharacter)
                    return false;

                if (profileComparisonScratchInUse)
                {
                    // A nested/occupied entry must not clear the outer walk's
                    // dictionaries. Its temporary maps are still cleared in
                    // this call's finally block.
                    shapes = new Dictionary<NativeSaveBinaryPreflight.TypeShape,
                        NativeSaveBinaryPreflight.TypeShape>();
                    fields = new Dictionary<NativeSaveBinaryPreflight.FieldShape,
                        NativeSaveBinaryPreflight.FieldShape>();
                }
                else
                {
                    profileComparisonScratchInUse = true;
                    ownsThreadScratch = true;
                    shapes = profileShapeComparisonScratch ??
                        (profileShapeComparisonScratch = new Dictionary<
                            NativeSaveBinaryPreflight.TypeShape,
                            NativeSaveBinaryPreflight.TypeShape>());
                    fields = profileFieldComparisonScratch ??
                        (profileFieldComparisonScratch = new Dictionary<
                            NativeSaveBinaryPreflight.FieldShape,
                            NativeSaveBinaryPreflight.FieldShape>());
                }

                int budget = 8192;
                return ShapeContentEquals(left.Root, right.Root, shapes, fields,
                    ref budget);
            }
            catch (Exception)
            {
                // Profiles are mutable input, so concurrent mutation or a
                // hostile collection must turn comparison into refusal.
                return false;
            }
            finally
            {
                try
                {
                    if (shapes != null) shapes.Clear();
                }
                finally
                {
                    try
                    {
                        if (fields != null) fields.Clear();
                    }
                    finally
                    {
                        if (ownsThreadScratch)
                            profileComparisonScratchInUse = false;
                        Interlocked.Increment(ref ProfileContentEqualsCallCount);
                        Interlocked.Add(ref ProfileContentEqualsElapsedTicks,
                            Stopwatch.GetTimestamp() - startedTimestamp);
                    }
                }
            }
        }

        private static ProfileTopologyPlan TryBuildProfileTopologyPlan(
            NativeSaveBinaryPreflight.Profile left,
            NativeSaveBinaryPreflight.Profile right)
        {
            try
            {
                if (!ProfileHeaderAndStringScalarsEqual(left, right))
                    return null;
                NativeSaveBinaryPreflight.TypeShape leftRoot = left.Root;
                NativeSaveBinaryPreflight.TypeShape rightRoot = right.Root;
#if NATIVE_BOOTSTRAP_H1_PROFILE_TOPOLOGY_TESTS
                NotifyProfileTopologyConstructionForTest(
                    "after-profile-roots-captured", left, right, leftRoot,
                    rightRoot, null, null);
#endif
                var builder = new ProfileTopologyBuilder();
                if (!CaptureShapeTopology(leftRoot, rightRoot, builder))
                    return null;
                var plan = new ProfileTopologyPlan(left, right, leftRoot,
                    rightRoot, builder.ShapeTopology.ToArray(),
                    builder.FieldTopology.ToArray());
                // Only retain a receipt-local plan if its complete captured
                // topology still describes the live graph after the walk.
                return ProfileTopologyMatches(plan, left, right) ? plan : null;
            }
            catch (Exception)
            {
                // Plan construction is an optional acceleration. Any unusual
                // collection or concurrent mutation leaves the generic path.
                return null;
            }
        }

        private static bool CaptureShapeTopology(
            NativeSaveBinaryPreflight.TypeShape left,
            NativeSaveBinaryPreflight.TypeShape right,
            ProfileTopologyBuilder builder)
        {
            if (left == null || right == null) return left == right;
            if (builder.Shapes.TryGetValue(left, out var prior))
                return ReferenceEquals(prior, right);
            if (--builder.Budget < 0) return false;

            Dictionary<int, NativeSaveBinaryPreflight.FieldShape> leftFields =
                left.Fields;
            Dictionary<int, NativeSaveBinaryPreflight.FieldShape> rightFields =
                right.Fields;
            HashSet<int> leftOptionalHashes = left.OptionalHashes;
            HashSet<int> rightOptionalHashes = right.OptionalHashes;
            if (!ReferenceEquals(leftFields.Comparer,
                    EqualityComparer<int>.Default) ||
                !ReferenceEquals(rightFields.Comparer,
                    EqualityComparer<int>.Default) ||
                !ReferenceEquals(leftOptionalHashes.Comparer,
                    EqualityComparer<int>.Default) ||
                !ReferenceEquals(rightOptionalHashes.Comparer,
                    EqualityComparer<int>.Default) ||
                !string.Equals(left.Name, right.Name, StringComparison.Ordinal))
                return false;

            int maximumSnapshotItems = builder.Budget;
            if (!TryCaptureFieldDictionary(leftFields, maximumSnapshotItems,
                    out int[] leftKeys,
                    out NativeSaveBinaryPreflight.FieldShape[] leftValues) ||
                leftKeys.Length > maximumSnapshotItems ||
                !TryCaptureFieldDictionary(rightFields, maximumSnapshotItems,
                    out int[] rightKeys,
                    out NativeSaveBinaryPreflight.FieldShape[] rightValues) ||
                leftKeys.Length != rightKeys.Length)
                return false;

            int optionalSnapshotLimit = maximumSnapshotItems - leftKeys.Length;
            if (!TryCaptureOptionalHashes(leftOptionalHashes,
                    optionalSnapshotLimit, out int[] leftOptionalValues))
                return false;
#if NATIVE_BOOTSTRAP_H1_PROFILE_TOPOLOGY_TESTS
            NotifyProfileTopologyConstructionForTest(
                "after-left-optional-snapshot", null, null, left, right,
                null, null);
#endif
            if (!TryCaptureOptionalHashes(rightOptionalHashes,
                    optionalSnapshotLimit, out int[] rightOptionalValues) ||
                leftOptionalValues.Length != rightOptionalValues.Length ||
                !OptionalHashSnapshotsEqual(leftOptionalValues,
                    rightOptionalValues))
                return false;

            NativeSaveBinaryPreflight.FieldShape[] rightValuesByLeftIndex =
                new NativeSaveBinaryPreflight.FieldShape[leftKeys.Length];
            var capturedRightFields = new Dictionary<int,
                NativeSaveBinaryPreflight.FieldShape>(rightKeys.Length);
            for (int index = 0; index < rightKeys.Length; index++)
            {
                if (capturedRightFields.ContainsKey(rightKeys[index]))
                    return false;
                capturedRightFields.Add(rightKeys[index], rightValues[index]);
            }
            for (int index = 0; index < leftKeys.Length; index++)
            {
                if (!capturedRightFields.TryGetValue(leftKeys[index],
                        out NativeSaveBinaryPreflight.FieldShape matchingRight))
                    return false;
                rightValuesByLeftIndex[index] = matchingRight;
            }

            // Charge the exact captured left collections, in the same order
            // as ShapeContentEquals. The earlier cap only bounds allocations.
            if (leftKeys.Length > builder.Budget ||
                leftOptionalValues.Length > builder.Budget - leftKeys.Length)
                return false;
            builder.Budget -= leftKeys.Length + leftOptionalValues.Length;

            var topology = new ShapeTopology
            {
                Left = left,
                Right = right,
                LeftFields = leftFields,
                RightFields = rightFields,
                LeftOptionalHashes = leftOptionalHashes,
                RightOptionalHashes = rightOptionalHashes,
                LeftKeys = leftKeys,
                RightKeys = rightKeys,
                LeftValues = leftValues,
                RightValues = rightValues,
                LeftOptionalValues = leftOptionalValues,
                RightOptionalValues = rightOptionalValues
            };
            builder.ShapeTopology.Add(topology);
#if NATIVE_BOOTSTRAP_H1_PROFILE_TOPOLOGY_TESTS
            NotifyProfileTopologyConstructionForTest(
                "after-shape-collections-captured", null, null, left, right,
                null, null);
#endif

            builder.Shapes.Add(left, right);

            for (int index = 0; index < topology.LeftKeys.Length; index++)
            {
                if (topology.LeftValues[index] == null ||
                    !CaptureFieldTopology(topology.LeftValues[index],
                        rightValuesByLeftIndex[index], builder))
                    return false;
            }
#if NATIVE_BOOTSTRAP_H1_PROFILE_TOPOLOGY_TESTS
            NotifyProfileTopologyConstructionForTest(
                "after-shape-pairs-captured", null, null, left, right,
                null, null);
#endif
            return true;
        }

        private static bool CaptureFieldTopology(
            NativeSaveBinaryPreflight.FieldShape left,
            NativeSaveBinaryPreflight.FieldShape right,
            ProfileTopologyBuilder builder)
        {
            if (left == null || right == null) return left == right;
            if (builder.Fields.TryGetValue(left, out var prior))
                return ReferenceEquals(prior, right);
            if (--builder.Budget < 0) return false;
            builder.Fields.Add(left, right);
            if (!FieldScalarsEqual(left, right)) return false;
            NativeSaveBinaryPreflight.TypeShape leftRecord = left.Record;
            NativeSaveBinaryPreflight.TypeShape rightRecord = right.Record;
            NativeSaveBinaryPreflight.FieldShape leftElement = left.Element;
            NativeSaveBinaryPreflight.FieldShape rightElement = right.Element;
            NativeSaveBinaryPreflight.TypeShape leftJsonObject = left.JsonObject;
            NativeSaveBinaryPreflight.TypeShape rightJsonObject = right.JsonObject;
            var topology = new FieldTopology
            {
                Left = left,
                Right = right,
                LeftRecord = leftRecord,
                RightRecord = rightRecord,
                LeftElement = leftElement,
                RightElement = rightElement,
                LeftJsonObject = leftJsonObject,
                RightJsonObject = rightJsonObject
            };
            builder.FieldTopology.Add(topology);
#if NATIVE_BOOTSTRAP_H1_PROFILE_TOPOLOGY_TESTS
            NotifyProfileTopologyConstructionForTest(
                "after-field-edges-captured", null, null, null, null, left,
                right);
#endif
            bool childrenCaptured = CaptureShapeTopology(leftRecord, rightRecord,
                    builder) &&
                CaptureFieldTopology(leftElement, rightElement, builder) &&
                CaptureShapeTopology(leftJsonObject, rightJsonObject, builder);
#if NATIVE_BOOTSTRAP_H1_PROFILE_TOPOLOGY_TESTS
            if (childrenCaptured)
                NotifyProfileTopologyConstructionForTest(
                    "after-field-children-captured", null, null, null, null,
                    left, right);
#endif
            return childrenCaptured;
        }

        private static bool TryCaptureFieldDictionary(
            Dictionary<int, NativeSaveBinaryPreflight.FieldShape> fields,
            int maximumItems, out int[] keys,
            out NativeSaveBinaryPreflight.FieldShape[] values)
        {
            keys = null;
            values = null;
            if (fields == null || maximumItems < 0) return false;
            var capturedKeys = new List<int>();
            var capturedValues = new List<NativeSaveBinaryPreflight.FieldShape>();
            foreach (KeyValuePair<int, NativeSaveBinaryPreflight.FieldShape> entry
                    in fields)
            {
                if (capturedKeys.Count >= maximumItems) return false;
                capturedKeys.Add(entry.Key);
                capturedValues.Add(entry.Value);
            }
            keys = capturedKeys.ToArray();
            values = capturedValues.ToArray();
            return true;
        }

        private static bool TryCaptureOptionalHashes(HashSet<int> hashes,
            int maximumItems, out int[] values)
        {
            values = null;
            if (hashes == null || maximumItems < 0) return false;
            var captured = new List<int>();
            foreach (int hash in hashes)
            {
                if (captured.Count >= maximumItems) return false;
                captured.Add(hash);
            }
            values = captured.ToArray();
            return true;
        }

        private static bool OptionalHashSnapshotsEqual(int[] left, int[] right)
        {
            if (left == null || right == null || left.Length != right.Length)
                return false;
            var rightMembership = new HashSet<int>(right,
                EqualityComparer<int>.Default);
            if (rightMembership.Count != right.Length) return false;
            for (int index = 0; index < left.Length; index++)
                if (!rightMembership.Contains(left[index])) return false;
            return true;
        }

        private static bool ProfileTopologyMatches(ProfileTopologyPlan topology,
            NativeSaveBinaryPreflight.Profile left,
            NativeSaveBinaryPreflight.Profile right)
        {
            if (topology == null || !ReferenceEquals(left, topology.LeftProfile) ||
                !ReferenceEquals(right, topology.RightProfile) ||
                !ReferenceEquals(left.Root, topology.LeftRoot) ||
                !ReferenceEquals(right.Root, topology.RightRoot) ||
                !ProfileHeaderAndStringScalarsEqual(left, right))
                return false;

            for (int index = 0; index < topology.Shapes.Length; index++)
            {
                ShapeTopology shape = topology.Shapes[index];
                if (!string.Equals(shape.Left.Name, shape.Right.Name,
                        StringComparison.Ordinal) ||
                    !ReferenceEquals(shape.Left.Fields, shape.LeftFields) ||
                    !ReferenceEquals(shape.Right.Fields, shape.RightFields) ||
                    !ReferenceEquals(shape.Left.OptionalHashes,
                        shape.LeftOptionalHashes) ||
                    !ReferenceEquals(shape.Right.OptionalHashes,
                        shape.RightOptionalHashes) ||
                    !ReferenceEquals(shape.Left.Fields.Comparer,
                        EqualityComparer<int>.Default) ||
                    !ReferenceEquals(shape.Right.Fields.Comparer,
                        EqualityComparer<int>.Default) ||
                    !ReferenceEquals(shape.Left.OptionalHashes.Comparer,
                        EqualityComparer<int>.Default) ||
                    !ReferenceEquals(shape.Right.OptionalHashes.Comparer,
                        EqualityComparer<int>.Default) ||
                    shape.Left.Fields.Count != shape.LeftKeys.Length ||
                    shape.Right.Fields.Count != shape.RightKeys.Length ||
                    shape.Left.OptionalHashes.Count !=
                        shape.LeftOptionalValues.Length ||
                    shape.Right.OptionalHashes.Count !=
                        shape.RightOptionalValues.Length ||
                    !FieldDictionaryMatchesTopology(shape.Left.Fields,
                        shape.LeftKeys, shape.LeftValues) ||
                    !FieldDictionaryMatchesTopology(shape.Right.Fields,
                        shape.RightKeys, shape.RightValues) ||
                    !OptionalHashesMatchTopology(shape.Left.OptionalHashes,
                        shape.LeftOptionalValues) ||
                    !OptionalHashesMatchTopology(shape.Right.OptionalHashes,
                        shape.RightOptionalValues))
                    return false;
            }

            for (int index = 0; index < topology.Fields.Length; index++)
            {
                FieldTopology field = topology.Fields[index];
                if (!FieldScalarsEqual(field.Left, field.Right) ||
                    !ReferenceEquals(field.Left.Record, field.LeftRecord) ||
                    !ReferenceEquals(field.Right.Record, field.RightRecord) ||
                    !ReferenceEquals(field.Left.Element, field.LeftElement) ||
                    !ReferenceEquals(field.Right.Element, field.RightElement) ||
                    !ReferenceEquals(field.Left.JsonObject,
                        field.LeftJsonObject) ||
                    !ReferenceEquals(field.Right.JsonObject,
                        field.RightJsonObject))
                    return false;
            }
            return true;
        }

        private static bool FieldDictionaryMatchesTopology(
            Dictionary<int, NativeSaveBinaryPreflight.FieldShape> fields,
            int[] keys,
            NativeSaveBinaryPreflight.FieldShape[] values)
        {
            if (fields == null || keys == null || values == null ||
                fields.Count != keys.Length || keys.Length != values.Length)
                return false;
            int index = 0;
            foreach (KeyValuePair<int, NativeSaveBinaryPreflight.FieldShape> entry
                    in fields)
            {
                if (index >= keys.Length || entry.Key != keys[index] ||
                    !ReferenceEquals(entry.Value, values[index]))
                    return false;
                index++;
            }
            return index == keys.Length;
        }

        private static bool OptionalHashesMatchTopology(HashSet<int> hashes,
            int[] expected)
        {
            if (hashes == null || expected == null ||
                hashes.Count != expected.Length)
                return false;
            int index = 0;
            foreach (int hash in hashes)
            {
                if (index >= expected.Length || hash != expected[index])
                    return false;
                index++;
            }
            return index == expected.Length;
        }

        private static bool ProfileHeaderAndStringScalarsEqual(
            NativeSaveBinaryPreflight.Profile left,
            NativeSaveBinaryPreflight.Profile right)
        {
            return left != null && right != null && left.Strings != null &&
                right.Strings != null && left.Root != null && right.Root != null &&
                left.HeaderToken != null && right.HeaderToken != null &&
                left.HeaderToken.Length <= NativeSaveBinaryPreflight.HeaderBytes &&
                right.HeaderToken.Length <= NativeSaveBinaryPreflight.HeaderBytes &&
                left.Enums == right.Enums &&
                BytesEqual(left.HeaderToken, right.HeaderToken) &&
                left.Strings.TableLayout == right.Strings.TableLayout &&
                left.Strings.RawLayout == right.Strings.RawLayout &&
                left.Strings.TableXorLowCharacters ==
                    right.Strings.TableXorLowCharacters &&
                left.Strings.RawXorLowCharacters ==
                    right.Strings.RawXorLowCharacters &&
                left.Strings.CharacterLayout == right.Strings.CharacterLayout &&
                left.Strings.XorCharacter == right.Strings.XorCharacter;
        }

        private static bool FieldScalarsEqual(
            NativeSaveBinaryPreflight.FieldShape left,
            NativeSaveBinaryPreflight.FieldShape right)
        {
            return left != null && right != null &&
                string.Equals(left.Name, right.Name, StringComparison.Ordinal) &&
                left.Hash == right.Hash && left.Kind == right.Kind &&
                ReferenceEquals(left.EnumType, right.EnumType) &&
                Equals(left.ValidateText, right.ValidateText) &&
                left.MaximumItems == right.MaximumItems &&
                left.AllowNull == right.AllowNull &&
                left.AllowJson == right.AllowJson;
        }

        private static bool ShapeContentEquals(
            NativeSaveBinaryPreflight.TypeShape left,
            NativeSaveBinaryPreflight.TypeShape right,
            Dictionary<NativeSaveBinaryPreflight.TypeShape,
                NativeSaveBinaryPreflight.TypeShape> shapes,
            Dictionary<NativeSaveBinaryPreflight.FieldShape,
                NativeSaveBinaryPreflight.FieldShape> fields,
            ref int budget)
        {
            if (left == null || right == null) return left == right;
            if (shapes.TryGetValue(left, out var prior))
                return ReferenceEquals(prior, right);
            if (--budget < 0 || left.Fields.Count > budget ||
                left.OptionalHashes.Count > budget - left.Fields.Count)
                return false;
            budget -= left.Fields.Count + left.OptionalHashes.Count;
            shapes.Add(left, right);
            if (!string.Equals(left.Name, right.Name, StringComparison.Ordinal) ||
                left.Fields.Count != right.Fields.Count ||
                left.OptionalHashes.Count != right.OptionalHashes.Count ||
                (left.OptionalHashes.Count != 0 &&
                    !left.OptionalHashes.SetEquals(right.OptionalHashes)))
                return false;

            foreach (KeyValuePair<int, NativeSaveBinaryPreflight.FieldShape> pair in
                    left.Fields)
            {
                if (pair.Value == null ||
                    !right.Fields.TryGetValue(pair.Key, out var other) ||
                    !FieldContentEquals(pair.Value, other, shapes, fields,
                        ref budget))
                    return false;
            }
            return true;
        }

        private static bool FieldContentEquals(
            NativeSaveBinaryPreflight.FieldShape left,
            NativeSaveBinaryPreflight.FieldShape right,
            Dictionary<NativeSaveBinaryPreflight.TypeShape,
                NativeSaveBinaryPreflight.TypeShape> shapes,
            Dictionary<NativeSaveBinaryPreflight.FieldShape,
                NativeSaveBinaryPreflight.FieldShape> fields,
            ref int budget)
        {
            if (left == null || right == null) return left == right;
            if (fields.TryGetValue(left, out var prior))
                return ReferenceEquals(prior, right);
            if (--budget < 0) return false;
            fields.Add(left, right);
            return string.Equals(left.Name, right.Name, StringComparison.Ordinal) &&
                left.Hash == right.Hash && left.Kind == right.Kind &&
                ReferenceEquals(left.EnumType, right.EnumType) &&
                Equals(left.ValidateText, right.ValidateText) &&
                left.MaximumItems == right.MaximumItems &&
                left.AllowNull == right.AllowNull &&
                left.AllowJson == right.AllowJson &&
                ShapeContentEquals(left.Record, right.Record, shapes, fields,
                    ref budget) &&
                FieldContentEquals(left.Element, right.Element, shapes, fields,
                    ref budget) &&
                ShapeContentEquals(left.JsonObject, right.JsonObject, shapes,
                    fields, ref budget);
        }

        private static bool IsExactDeserializeTarget(MethodBase candidate)
        {
            if (!(candidate is MethodInfo method)) return false;
            try
            {
                ParameterInfo[] parameters = method.GetParameters();
                return method.IsStatic && !method.IsGenericMethod &&
                    method.MetadataToken == DeserializeInternalToken &&
                    string.Equals(method.Name, DeserializeInternalName,
                        StringComparison.Ordinal) &&
                    method.ReturnType == typeof(object) &&
                    string.Equals(method.DeclaringType?.FullName, "SmartSerializer",
                        StringComparison.Ordinal) && parameters.Length == 3 &&
                    parameters[0].ParameterType == typeof(Type) &&
                    parameters[1].ParameterType == typeof(BinaryReader) &&
                    string.Equals(parameters[2].ParameterType.FullName,
                        SerializerDataName, StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }

        private static bool SameMethodIdentity(MethodInfo left, MethodInfo right)
        {
            if (ReferenceEquals(left, right)) return true;
            try
            {
                return left != null && right != null && left.Equals(right) &&
                    ReferenceEquals(left.Module, right.Module) &&
                    left.MetadataToken == right.MetadataToken &&
                    ReferenceEquals(left.DeclaringType, right.DeclaringType);
            }
            catch (Exception) { return false; }
        }

        private static IEnumerable<CodeInstruction> RewriteActivatorEdge(
            IEnumerable<CodeInstruction> instructions)
        {
            if (instructions == null)
                throw new InvalidOperationException(
                    "the exact H1 serializer adapter received no IL instructions");

            MethodInfo activator = typeof(Activator).GetMethod(
                nameof(Activator.CreateInstance), new[] { typeof(Type) });
            MethodInfo dispatcher = typeof(NativeBootstrapH1PrivateSerializerProbe)
                .GetMethod(nameof(DispatchActivatorCreateInstance),
                    BindingFlags.Static | BindingFlags.NonPublic);
            if (activator == null || dispatcher == null)
                throw new InvalidOperationException(
                    "the exact H1 serializer Activator adapter methods are unavailable");

            var rewritten = new List<CodeInstruction>();
            int matches = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                if (instruction != null && instruction.Calls(activator))
                {
                    matches++;
                    var loadReader = new CodeInstruction(OpCodes.Ldarg_1);
                    loadReader.labels.AddRange(instruction.labels);
                    loadReader.blocks.AddRange(instruction.blocks);
                    rewritten.Add(loadReader);
                    rewritten.Add(new CodeInstruction(OpCodes.Ldarg_2));
                    rewritten.Add(new CodeInstruction(OpCodes.Call, dispatcher));
                }
                else
                {
                    rewritten.Add(instruction == null
                        ? null : new CodeInstruction(instruction));
                }
            }

            if (matches != 1)
                throw new InvalidOperationException(
                    "the exact H1 serializer target must contain exactly one Activator.CreateInstance(Type) edge");
            return rewritten;
        }

        private static bool TryCallOwnerFence(Func<bool> ownerFence,
            out string error)
        {
            error = "the exact H1 serializer owner or patch graph is stale";
            try
            {
                if (!ownerFence()) return false;
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                error = "the exact H1 serializer owner fence failed safely: " +
                    exception.GetType().FullName;
                return false;
            }
        }

        private static bool TryCloneScannerProfile(
            NativeSaveBinaryPreflight.Profile source,
            out NativeSaveBinaryPreflight.Profile copy, out string error)
        {
            copy = null;
            error = "the fixed H1 scanner profile is absent or malformed";
            if (source == null || source.HeaderToken == null ||
                source.Strings == null || source.Root == null)
                return false;

            try
            {
                var shapeCopies = new Dictionary<NativeSaveBinaryPreflight.TypeShape,
                    NativeSaveBinaryPreflight.TypeShape>();
                var fieldCopies = new Dictionary<NativeSaveBinaryPreflight.FieldShape,
                    NativeSaveBinaryPreflight.FieldShape>();
                int nodeBudget = 8192;
                NativeSaveBinaryPreflight.TypeShape root = CloneShape(source.Root,
                    shapeCopies, fieldCopies, ref nodeBudget);
                if (root == null || nodeBudget < 0) return false;

                copy = new NativeSaveBinaryPreflight.Profile
                {
                    HeaderToken = (byte[])source.HeaderToken.Clone(),
                    Strings = new NativeSaveBinaryPreflight.StringProfile
                    {
                        TableLayout = source.Strings.TableLayout,
                        RawLayout = source.Strings.RawLayout,
                        TableXorLowCharacters = source.Strings.TableXorLowCharacters,
                        RawXorLowCharacters = source.Strings.RawXorLowCharacters,
                        CharacterLayout = source.Strings.CharacterLayout,
                        XorCharacter = source.Strings.XorCharacter
                    },
                    Enums = source.Enums,
                    Root = root
                };
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                copy = null;
                error = "the fixed H1 scanner profile could not be cloned safely: " +
                    exception.GetType().FullName;
                return false;
            }
        }

        private static NativeSaveBinaryPreflight.TypeShape CloneShape(
            NativeSaveBinaryPreflight.TypeShape source,
            Dictionary<NativeSaveBinaryPreflight.TypeShape,
                NativeSaveBinaryPreflight.TypeShape> copies,
            Dictionary<NativeSaveBinaryPreflight.FieldShape,
                NativeSaveBinaryPreflight.FieldShape> fieldCopies,
            ref int nodeBudget)
        {
            if (source == null) return null;
            if (copies.TryGetValue(source, out var existing)) return existing;
            if (--nodeBudget < 0 || source.Fields.Count > nodeBudget ||
                source.OptionalHashes.Count > nodeBudget - source.Fields.Count)
                throw new InvalidOperationException(
                "the scanner shape exceeds its private-copy budget");
            nodeBudget -= source.Fields.Count + source.OptionalHashes.Count;

            var clone = new NativeSaveBinaryPreflight.TypeShape { Name = source.Name };
            copies.Add(source, clone);
            foreach (KeyValuePair<int, NativeSaveBinaryPreflight.FieldShape> entry in
                     source.Fields)
            {
                if (entry.Value == null ||
                    !clone.TryAddField(CloneField(entry.Value, copies,
                        fieldCopies, ref nodeBudget)) ||
                    !clone.Fields.ContainsKey(entry.Key))
                    throw new InvalidOperationException(
                        "the scanner shape contains a duplicate or inconsistent field");
            }
            foreach (int optionalHash in source.OptionalHashes)
            {
                if (clone.Fields.ContainsKey(optionalHash) ||
                    !clone.OptionalHashes.Add(optionalHash))
                    throw new InvalidOperationException(
                        "the scanner shape contains an inconsistent optional field");
            }
            return clone;
        }

        private static NativeSaveBinaryPreflight.FieldShape CloneField(
            NativeSaveBinaryPreflight.FieldShape source,
            Dictionary<NativeSaveBinaryPreflight.TypeShape,
                NativeSaveBinaryPreflight.TypeShape> shapeCopies,
            Dictionary<NativeSaveBinaryPreflight.FieldShape,
                NativeSaveBinaryPreflight.FieldShape> fieldCopies,
            ref int nodeBudget)
        {
            if (source == null) return null;
            if (fieldCopies.TryGetValue(source, out var existing)) return existing;
            if (--nodeBudget < 0) throw new InvalidOperationException(
                "the scanner shape exceeds its private-copy budget");

            var clone = new NativeSaveBinaryPreflight.FieldShape
            {
                Name = source.Name,
                Hash = source.Hash,
                Kind = source.Kind,
                EnumType = source.EnumType,
                ValidateText = source.ValidateText,
                MaximumItems = source.MaximumItems,
                AllowNull = source.AllowNull,
                AllowJson = source.AllowJson
            };
            fieldCopies.Add(source, clone);
            clone.Record = CloneShape(source.Record, shapeCopies, fieldCopies,
                ref nodeBudget);
            clone.Element = CloneField(source.Element, shapeCopies, fieldCopies,
                ref nodeBudget);
            clone.JsonObject = CloneShape(source.JsonObject, shapeCopies,
                fieldCopies, ref nodeBudget);
            return clone;
        }

        private static byte[] ComputeSha256(byte[] bytes)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return sha.ComputeHash(bytes);
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left == null || right == null || left.Length != right.Length)
                return false;
            int difference = 0;
            for (int index = 0; index < left.Length; index++)
                difference |= left[index] ^ right[index];
            return difference == 0;
        }

        private static string ToHex(byte[] bytes)
        {
            if (bytes == null) return string.Empty;
            char[] result = new char[bytes.Length * 2];
            const string digits = "0123456789ABCDEF";
            for (int index = 0; index < bytes.Length; index++)
            {
                result[index * 2] = digits[bytes[index] >> 4];
                result[index * 2 + 1] = digits[bytes[index] & 0x0F];
            }
            return new string(result);
        }

        [HarmonyPatch]
        private static class AdapterPatch
        {
            private static MethodBase TargetMethod()
            {
                if (!TryGetRuntimeAdapterTarget(out MethodBase target))
                    return null;
                return target;
            }

            // The aggregate installs and pins this exact transpiler. It
            // replaces one call edge only; the native DeserializeInternal
            // body still owns the subsequent DeserializeInto work.
            [HarmonyTranspiler]
            internal static IEnumerable<CodeInstruction> Transpiler(
                IEnumerable<CodeInstruction> instructions) =>
                RewriteActivatorEdge(instructions);
        }

        private static bool TryGetRuntimeAdapterTarget(out MethodBase target)
        {
            target = null;
            try
            {
                const BindingFlags flags = BindingFlags.Static |
                    BindingFlags.Public | BindingFlags.NonPublic |
                    BindingFlags.DeclaredOnly;
                MethodInfo[] methods = typeof(SmartSerializer).GetMethods(flags);
                for (int index = 0; index < methods.Length; index++)
                {
                    MethodInfo candidate = methods[index];
                    if (!IsExactDeserializeTarget(candidate)) continue;
                    if (target != null) return false;
                    target = candidate;
                }
                return target != null;
            }
            catch (Exception)
            {
                target = null;
                return false;
            }
        }
    }
}
