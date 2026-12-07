using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using GraveyardKeeperCoop.Multiplayer;
using GraveyardKeeperCoop.Network;
using HarmonyLib;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Owns the exact native host new-game assignment and timer graph. Until
    /// durable H2 and own-install authority exists, it refuses the original
    /// native completion and fails the exact load owner visibly.
    /// </summary>
    [HarmonyPatch]
    internal static partial class NativeCampaignBootstrapPatches
    {
        private const BindingFlags Members = BindingFlags.Instance |
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly object ShapeGate = new object();
        private static readonly object NativePayloadPatchGraphGate = new object();
        private static NativeCampaignBootstrapIngress.NativeShapes shapes;
        private static string nativePayloadPatchGraphFingerprint;
        private static MethodBase[] nativePayloadPatchGraphTargets;
        private static Type[] nativePayloadPatchGraphNoInitializerTypes;
        private static string nativePayloadPatchGraphOwnerId;
        private static bool createNewSaveFenceSupported;
        private static bool firstTimerFenceSupported;
        private static string createNewSaveFenceFailure;
        private static string firstTimerFenceFailure;
        private static bool nativePayloadActionFenceSupported;
        private static bool nativePayloadSaveFenceSupported;
        private static bool nativePayloadDelayedActionFenceSupported;
        private static bool nativePayloadDelayTargetSupported;
        private static bool nativePayloadDelayCallsiteFenceSupported;
        private static bool nativePayloadWriterTargetSupported;
        private static string nativePayloadFenceFailure;

        // The existing shared AddTimer prefixes may recognize an exact
        // received/local native-read continuation. Bootstrap admission is
        // permitted only outside those passive thread-local callback scopes.
        internal static bool HasNoActiveNativeMapReadScopes =>
            !ReceivedSaveNativeReadCoordinator.HasActiveNativeMapTimerCaptureScope &&
            !LocalHostNativeReadCoordinator.HasActivePostDecodeNativeMapTimerCaptureScope;

        private sealed class PatchFingerprintEntry
        {
            internal PatchFingerprintEntry(int index, MethodInfo method, string owner,
                int priority, string[] before, string[] after)
            {
                Index = index;
                Method = method;
                Owner = owner;
                Priority = priority;
                Before = before == null ? Array.Empty<string>() :
                    (string[])before.Clone();
                After = after == null ? Array.Empty<string>() :
                    (string[])after.Clone();
            }

            internal int Index { get; }
            internal MethodInfo Method { get; }
            internal string Owner { get; }
            internal int Priority { get; }
            internal string[] Before { get; }
            internal string[] After { get; }
        }

        /// <summary>
        /// Player-facing notice for a refused host new game, set by the main menu.
        /// The refusal has already returned the host to the title screen.
        /// </summary>
        internal static Action HostNewGameRefused { get; set; }

        private static IEnumerable<MethodBase> TargetMethods()
        {
            if (TryResolveShapes(out var native, out _))
                yield return native.OnNewGame;
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First + 2)]
        private static bool OnNewGame_Prefix(SaveSlotsMenuGUI __instance,
            GJCommons.VoidDelegate __0,
            out NativeCampaignBootstrapCoordinator.OnNewGameBodyScope __state,
            bool __runOriginal = true)
        {
            __state = null;
            if (!__runOriginal) return false;
            if (SteamLobbyManager.Instance?.IsInLobby != true) return true;

            NativeCampaignBootstrapCoordinator.BeginResult result =
                NativeCampaignBootstrapCoordinator.TryBeginOnNewGame(
                    __instance, __0,
                    createNewSaveFenceSupported && firstTimerFenceSupported,
                    createNewSaveFenceFailure ?? firstTimerFenceFailure ??
                        "the exact native callback fences are unavailable",
                    out __state, out string error);
            if (result == NativeCampaignBootstrapCoordinator.BeginResult.NotApplicable)
                return true;
            if (result != NativeCampaignBootstrapCoordinator.BeginResult.Started ||
                __state == null)
            {
                if (!string.IsNullOrEmpty(error))
                    CoopMod.Logger.LogError("[NativeBootstrap] Refused host new-game entry: " +
                        error);
                try { HostNewGameRefused?.Invoke(); }
                catch (Exception exception)
                {
                    CoopMod.Logger.LogWarning("[NativeBootstrap] The refusal notice failed: " +
                        exception.Message);
                }
                return false;
            }
            return true;
        }

        [HarmonyPostfix]
        private static void OnNewGame_Postfix(
            NativeCampaignBootstrapCoordinator.OnNewGameBodyScope __state) =>
            __state?.Dispose();

        [HarmonyFinalizer]
        private static Exception OnNewGame_Finalizer(Exception __exception,
            NativeCampaignBootstrapCoordinator.OnNewGameBodyScope __state)
        {
            __state?.Dispose();
            return __exception;
        }

        [HarmonyPatch]
        private static class CreateNewSavePatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                if (TryResolveShapes(out var native, out _))
                    yield return native.CreateNewSave;
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First + 2)]
            private static bool Prefix(ref Action __0,
                out NativeCampaignBootstrapCoordinator.CreateNewSaveScope __state,
                bool __runOriginal = true)
            {
                __state = null;
                if (!__runOriginal) return false;
                if (SteamLobbyManager.Instance?.IsInLobby != true) return true;
                return NativeCampaignBootstrapCoordinator.TryEnterCreateNewSave(
                    ref __0, out __state);
            }

            [HarmonyPostfix]
            private static void Postfix(
                NativeCampaignBootstrapCoordinator.CreateNewSaveScope __state) =>
                __state?.Complete();

            [HarmonyFinalizer]
            private static Exception Finalizer(Exception __exception,
                NativeCampaignBootstrapCoordinator.CreateNewSaveScope __state)
            {
                if (__state == null) return __exception;
                return __state.CompleteFinalization(__exception);
            }

            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(
                IEnumerable<CodeInstruction> instructions, ILGenerator generator,
                MethodBase __originalMethod)
            {
                IList<CodeInstruction> original = instructions?.ToList();
                string error = null;
                ConstructorInfo gameSaveConstructor = typeof(GameSave).GetConstructor(
                    Members, null, Type.EmptyTypes, null);
                if (original == null || generator == null ||
                    !TryResolveShapes(out var native, out error) ||
                    !NativeCampaignBootstrapCoordinator.TryResolveNativePayloadH1Shapes(
                        out _, out _, out _, out error) ||
                    !ReferenceEquals(__originalMethod, native.CreateNewSave) ||
                    gameSaveConstructor == null ||
                    !TryReplaceExact(original, instruction =>
                            instruction.opcode == OpCodes.Newobj &&
                            Equals(instruction.operand, gameSaveConstructor),
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.CreateNativeBootstrapH1GameSave)),
                        OpCodes.Call, out IList<CodeInstruction> rootRewritten) ||
                    !TryReplaceExact(rootRewritten, instruction =>
                            instruction.opcode == OpCodes.Stfld &&
                            Equals(instruction.operand, native.MainGameSave),
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.StoreNativeNewSave),
                            typeof(MainGame), typeof(GameSave)), OpCodes.Call,
                        out IList<CodeInstruction> assignmentRewritten) ||
                    !TryReplaceExact(assignmentRewritten, instruction =>
                            IsCallTo(instruction, native.AddTimer),
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.ScheduleFirstTimer),
                            typeof(float), typeof(GJTimer.VoidDelegate)), OpCodes.Call,
                        out IList<CodeInstruction> timerRewritten) ||
                    !TryReplaceExact(timerRewritten, instruction =>
                            IsCallTo(instruction, native.PlayerDefaultPositionGetter),
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.ReadOwnedDefaultPosition)),
                        OpCodes.Call, out IList<CodeInstruction> originRewritten) ||
                    !TryInjectFences(originRewritten, generator, __originalMethod,
                        out IList<CodeInstruction> fenced, out error,
                        called => Equals(called, native.CreateNewSaveLog) ||
                            called.Name == "StoreNativeNewSave" ||
                            called.Name == "ScheduleFirstTimer"))
                {
                    createNewSaveFenceSupported = false;
                    createNewSaveFenceFailure = error ??
                        "the exact CreateNewSave assignment/timer IL shape was refused";
                    return original ?? Enumerable.Empty<CodeInstruction>();
                }

                createNewSaveFenceSupported = true;
                createNewSaveFenceFailure = null;
                return fenced;
            }
        }

        [HarmonyPatch]
        private static class FirstTimerPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                if (TryResolveShapes(out var native, out _))
                    yield return native.FirstTimerCallback;
            }

            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(
                IEnumerable<CodeInstruction> instructions, ILGenerator generator,
                MethodBase __originalMethod)
            {
                IList<CodeInstruction> original = instructions?.ToList();
                string error = null;
                if (original == null || generator == null ||
                    !TryResolveShapes(out var native, out error) ||
                    !ReferenceEquals(__originalMethod, native.FirstTimerCallback) ||
                    !TryReplaceExact(original, instruction =>
                            IsCallTo(instruction, native.AddTimer),
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.ScheduleCompletionTimer),
                            typeof(float), typeof(GJTimer.VoidDelegate)), OpCodes.Call,
                        out IList<CodeInstruction> timerRewritten) ||
                    !TryInjectFences(timerRewritten, generator, __originalMethod,
                        out IList<CodeInstruction> fenced, out error))
                {
                    firstTimerFenceSupported = false;
                    firstTimerFenceFailure = error ??
                        "the exact first-timer callback IL shape was refused";
                    return original ?? Enumerable.Empty<CodeInstruction>();
                }

                firstTimerFenceSupported = true;
                firstTimerFenceFailure = null;
                return fenced;
            }
        }

        [HarmonyPatch]
        private static class InitPlayersInventoryPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                if (TryResolveShapes(out var native, out _))
                    yield return native.InitPlayersInventory;
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First + 2)]
            private static bool Prefix(GameSave __instance,
                out NativeCampaignBootstrapCoordinator.InventoryInitScope __state,
                bool __runOriginal = true)
            {
                __state = null;
                if (!__runOriginal)
                {
                    NativeCampaignBootstrapCoordinator.FailCurrentNativeInventoryInit();
                    return false;
                }
                return NativeCampaignBootstrapCoordinator.TryBeginNativeInventoryInit(
                    __instance, out __state);
            }

            [HarmonyPostfix]
            private static void Postfix(GameSave __instance,
                NativeCampaignBootstrapCoordinator.InventoryInitScope __state,
                bool __runOriginal = true) =>
                NativeCampaignBootstrapCoordinator.CompleteNativeInventoryInit(
                    __instance, __state, __runOriginal);

            [HarmonyFinalizer]
            private static Exception Finalizer(Exception __exception,
                NativeCampaignBootstrapCoordinator.InventoryInitScope __state)
            {
                NativeCampaignBootstrapCoordinator.FinalizeNativeInventoryInit(
                    __state, __exception);
                return __exception;
            }

            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(
                IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
            {
                IList<CodeInstruction> original = instructions?.ToList();
                IList<CodeInstruction> rewritten = original;
                string error = null;
                MethodInfo setSize = typeof(Item).GetMethod("SetInventorySize", Members,
                    null, new[] { typeof(int) }, null);
                MethodInfo setParam = typeof(Item).GetMethod("SetParam", Members,
                    null, new[] { typeof(string), typeof(float) }, null);
                PropertyInfo hp = typeof(Item).GetProperty("hp", Members);
                MethodInfo setHp = hp?.GetSetMethod(true);
                ConstructorInfo inventoryConstructor = typeof(Item).GetConstructor(
                    Members, null, new[] { typeof(string) }, null);
                if (original == null ||
                    !TryResolveShapes(out var native, out error) ||
                    !NativeCampaignBootstrapCoordinator.TryResolveNativePayloadH1Shapes(
                        out _, out _, out _, out error) ||
                    !ReferenceEquals(__originalMethod, native.InitPlayersInventory) ||
                    inventoryConstructor == null || setSize == null || setParam == null ||
                    setHp == null ||
                    !TryReplaceExact(rewritten, instruction =>
                            instruction.opcode == OpCodes.Newobj &&
                            Equals(instruction.operand, inventoryConstructor),
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.CreateNativeBootstrapH1Inventory),
                            typeof(string)), OpCodes.Call, out rewritten) ||
                    !TryReplaceExact(rewritten, instruction => IsCallTo(instruction,
                            setSize),
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.SetNativeBootstrapH1InventorySize),
                            typeof(Item), typeof(int)), OpCodes.Call, out rewritten) ||
                    !TryReplaceAllExact(rewritten, instruction => IsCallTo(instruction,
                            setParam), 3,
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.SetNativeBootstrapH1Parameter),
                            typeof(Item), typeof(string), typeof(float)),
                        OpCodes.Call, out rewritten) ||
                    !TryReplaceExact(rewritten, instruction => IsCallTo(instruction,
                            setHp),
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.SetNativeBootstrapH1ItemHp),
                            typeof(Item), typeof(float)), OpCodes.Call, out rewritten) ||
                    !TryInsertH1InventoryLogFence(rewritten,
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.ArmNativeBootstrapH1InventoryWrites)),
                        out rewritten, out error))
                {
                    MarkNativeBootstrapH1InventoryRewrite(false,
                        error ?? "the exact native inventory write edges could not be adapted");
                    return original ?? Enumerable.Empty<CodeInstruction>();
                }

                MarkNativeBootstrapH1InventoryRewrite(true, null);
                return rewritten;
            }
        }

        [HarmonyPatch]
        private static class NativeInitialActionPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                if (NativeCampaignBootstrapIngress.TryDiscoverNativePayloadPatchTargets(
                        out var native, out string error))
                    yield return native.Bootstrap.OnNewGameCompletion;
                else
                    nativePayloadFenceFailure = error;
            }

            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(
                IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
            {
                IList<CodeInstruction> original = instructions?.ToList();
                string error = null;
                string streamError = null;
                if (original == null ||
                    !TryResolveNativePayloadPatchShapes(out var native, out error) ||
                    !ReferenceEquals(__originalMethod, native.Bootstrap.OnNewGameCompletion) ||
                    !IsExactNativeOriginalStream(original, __originalMethod,
                        out streamError) ||
                    !TryReplaceExact(original, instruction =>
                            instruction.opcode == OpCodes.Stfld &&
                            Equals(instruction.operand, native.Bootstrap.MainGamePlayer),
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.StoreNativeBootstrapPlayer),
                            typeof(MainGame), typeof(WorldGameObject)), OpCodes.Call,
                        out IList<CodeInstruction> playerRewritten) ||
                    !TryReplaceExact(playerRewritten, instruction =>
                            instruction.opcode == OpCodes.Stsfld &&
                            Equals(instruction.operand, native.IntroFirstShow),
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.StoreNativeBootstrapIntro),
                            typeof(bool)), OpCodes.Call, out IList<CodeInstruction> introRewritten))
                {
                    nativePayloadActionFenceSupported = false;
                    nativePayloadFenceFailure = string.IsNullOrEmpty(error) ?
                        (string.IsNullOrEmpty(streamError) ?
                            "the exact original player/Intro stores could not be deferred" : streamError) : error;
                    return original ?? Enumerable.Empty<CodeInstruction>();
                }

                nativePayloadActionFenceSupported = true;
                nativePayloadFenceFailure = null;
                return introRewritten;
            }
        }

        [HarmonyPatch]
        private static class NativeInitialSavePatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                if (NativeCampaignBootstrapIngress.TryDiscoverNativePayloadPatchTargets(
                        out var native, out string error))
                    yield return native.SaveGame;
                else
                    nativePayloadFenceFailure = error;
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First + 3)]
            private static bool Prefix(SaveSlotData __0, GameSave __1,
                ref PlatformSpecific.OnSaveCompleteDelegate __2,
                out NativeCampaignBootstrapCoordinator.NativePayloadSaveCallScope __state,
                bool __runOriginal = true)
            {
                __state = null;
                if (!__runOriginal) return false;
                return NativeCampaignBootstrapCoordinator.TryBeginNativeBootstrapSave(
                    __0, __1, ref __2, out __state);
            }

            [HarmonyPostfix]
            private static void Postfix(
                NativeCampaignBootstrapCoordinator.NativePayloadSaveCallScope __state) =>
                __state?.Complete();

            [HarmonyFinalizer]
            private static Exception Finalizer(Exception __exception,
                NativeCampaignBootstrapCoordinator.NativePayloadSaveCallScope __state) =>
                __state == null ? __exception : __state.Finalize(__exception);

            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(
                IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
            {
                IList<CodeInstruction> original = instructions?.ToList();
                string error = null;
                string streamError = null;
                if (original == null ||
                    !TryResolveNativePayloadPatchShapes(out var native, out error) ||
                    !ReferenceEquals(__originalMethod, native.SaveGame) ||
                    !IsExactNativeOriginalStream(original, __originalMethod,
                        out streamError) ||
                    !TryReplaceExact(original, instruction =>
                            IsCallTo(instruction, native.DebugLog),
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.LogNativeBootstrapBoundary),
                            typeof(object)), OpCodes.Call,
                        out IList<CodeInstruction> rewritten))
                {
                    nativePayloadSaveFenceSupported = false;
                    nativePayloadFenceFailure = string.IsNullOrEmpty(error) ?
                        (string.IsNullOrEmpty(streamError) ?
                            "the native SaveGame log fence could not be installed" : streamError) : error;
                    return original ?? Enumerable.Empty<CodeInstruction>();
                }
                nativePayloadSaveFenceSupported = true;
                nativePayloadFenceFailure = null;
                return rewritten;
            }
        }

        [HarmonyPatch]
        private static class NativeInitialDelayPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                if (NativeCampaignBootstrapIngress.TryDiscoverNativePayloadPatchTargets(
                        out var native, out string error))
                {
                    nativePayloadDelayTargetSupported = true;
                    yield return native.DelayByOneFrame;
                }
                else
                    nativePayloadFenceFailure = error;
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First + 3)]
            private static bool Prefix(ref Action __0,
                out NativeCampaignBootstrapCoordinator.NativePayloadDelayCallScope __state,
                bool __runOriginal = true)
            {
                __state = null;
                if (!__runOriginal) return false;
                return NativeCampaignBootstrapCoordinator.TryWrapNativeBootstrapDelay(
                    ref __0, out __state);
            }

            [HarmonyPostfix]
            private static void Postfix(
                NativeCampaignBootstrapCoordinator.NativePayloadDelayCallScope __state) =>
                __state?.Complete();

            [HarmonyFinalizer]
            private static Exception Finalizer(Exception __exception,
                NativeCampaignBootstrapCoordinator.NativePayloadDelayCallScope __state) =>
                __state == null ? __exception : __state.Finalize(__exception);

            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(
                IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
            {
                IList<CodeInstruction> original = instructions?.ToList();
                string error = null;
                string streamError = null;
                if (original == null ||
                    !TryResolveNativePayloadPatchShapes(out var native, out error) ||
                    !ReferenceEquals(__originalMethod, native.DelayByOneFrame) ||
                    !IsExactNativeOriginalStream(original, __originalMethod,
                        out streamError) ||
                    !TryReplaceExact(original, instruction =>
                            IsCallTo(instruction, native.AddTimer),
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.ScheduleNativeBootstrapDelay),
                            typeof(float), typeof(GJTimer.VoidDelegate)), OpCodes.Call,
                        out IList<CodeInstruction> rewritten))
                {
                    nativePayloadDelayCallsiteFenceSupported = false;
                    nativePayloadFenceFailure = string.IsNullOrEmpty(error) ?
                        (string.IsNullOrEmpty(streamError) ?
                            "the exact DelayByOneFrame timer callsite could not be redirected" :
                            streamError) : error;
                    return original ?? Enumerable.Empty<CodeInstruction>();
                }
                nativePayloadDelayCallsiteFenceSupported = true;
                nativePayloadFenceFailure = null;
                return rewritten;
            }
        }

        [HarmonyPatch]
        private static class NativeInitialDelayedActionPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                if (NativeCampaignBootstrapIngress.TryDiscoverNativePayloadPatchTargets(
                        out var native, out string error))
                    yield return native.SaveGameDelayedAction;
                else
                    nativePayloadFenceFailure = error;
            }

            [HarmonyTranspiler]
            private static IEnumerable<CodeInstruction> Transpiler(
                IEnumerable<CodeInstruction> instructions, ILGenerator generator,
                MethodBase __originalMethod)
            {
                IList<CodeInstruction> original = instructions?.ToList();
                string error = null;
                string streamError = null;
                if (original == null || generator == null ||
                    !TryResolveNativePayloadPatchShapes(out var native, out error) ||
                    !ReferenceEquals(__originalMethod, native.SaveGameDelayedAction) ||
                    !IsExactNativeOriginalStream(original, __originalMethod,
                        out streamError) ||
                    !TryReplaceExact(original, instruction =>
                            IsCallTo(instruction, native.DebugLog),
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.LogNativeBootstrapBoundary),
                            typeof(object)), OpCodes.Call,
                        out IList<CodeInstruction> logged) ||
                    !TryInsertPostCallFence(logged, instruction =>
                            IsCallTo(instruction, native.GetNewSlotFilename),
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.RecordNativeBootstrapSlotFilename),
                        typeof(string)), out IList<CodeInstruction> rewritten))
                {
                    nativePayloadDelayedActionFenceSupported = false;
                    nativePayloadFenceFailure = string.IsNullOrEmpty(error) ?
                        (string.IsNullOrEmpty(streamError) ?
                            "the actual slot allocator callbacks could not be fenced" : streamError) : error;
                    return original ?? Enumerable.Empty<CodeInstruction>();
                }
                if (!TryRedirectExactWriterCallsite(rewritten, generator,
                        instruction => IsCallTo(instruction, native.SaveSlotInfoAndData),
                        native.SaveSlotInfoAndData,
                        CoordinatorMethod(nameof(
                            NativeCampaignBootstrapCoordinator.ConsumeNativeBootstrapSlotWriterCallsite),
                            typeof(SaveSlotData), typeof(GameSave),
                            typeof(PlatformSpecific.OnSaveCompleteDelegate)),
                        out IList<CodeInstruction> writerRedirected))
                {
                    nativePayloadDelayedActionFenceSupported = false;
                    nativePayloadFenceFailure = "the exact native writer callsite could not be redirected before method entry";
                    return original;
                }
                nativePayloadDelayedActionFenceSupported = true;
                nativePayloadFenceFailure = null;
                return writerRedirected;
            }
        }

        [HarmonyPatch]
        private static class NativeInitialSlotWriterPatch
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                if (NativeCampaignBootstrapIngress.TryDiscoverNativePayloadPatchTargets(
                        out var native, out string error))
                {
                    nativePayloadWriterTargetSupported = true;
                    yield return native.SaveSlotInfoAndData;
                }
                else
                    nativePayloadFenceFailure = error;
            }

            [HarmonyPrefix]
            [HarmonyPriority(Priority.First + 3)]
            private static bool Prefix(SaveSlotData __0, GameSave __1,
                PlatformSpecific.OnSaveCompleteDelegate __2, bool __runOriginal = true)
            {
                if (!__runOriginal) return false;
                return NativeCampaignBootstrapCoordinator.AllowNativeSlotInfoWriter(
                    __0, __1, __2);
            }
        }

        internal static bool IsNativeBootstrapH1PayloadRewriteSupportCurrent(
            out string error)
        {
            string[] missing = new[]
            {
                nativePayloadActionFenceSupported ? null : "initial Action rewrite",
                nativePayloadSaveFenceSupported ? null : "SaveGame log rewrite",
                nativePayloadDelayedActionFenceSupported ? null : "slot allocator rewrites",
                nativePayloadDelayTargetSupported ? null : "DelayByOneFrame target discovery",
                nativePayloadDelayCallsiteFenceSupported ? null : "DelayByOneFrame timer-call rewrite",
                nativePayloadWriterTargetSupported ? null : "slot writer target discovery"
            }.Where(value => value != null).ToArray();
            if (missing.Length != 0)
            {
                error = "one or more exact native H1 payload rewrites were not emitted: " +
                    string.Join(", ", missing);
                return false;
            }
            error = string.Empty;
            return true;
        }

        internal static bool ValidateInstalled(out string error)
        {
            if (!TryResolveShapes(out var native, out error)) return false;
            if (!createNewSaveFenceSupported || !firstTimerFenceSupported)
            {
                error = createNewSaveFenceFailure ?? firstTimerFenceFailure ??
                    "one or more native bootstrap continuation fences are unavailable";
                return false;
            }
            MethodInfo inventoryPrefix = typeof(InitPlayersInventoryPatch).GetMethod(
                "Prefix", BindingFlags.Static | BindingFlags.NonPublic);
            HarmonyLib.Patches inventoryPatches = Harmony.GetPatchInfo(
                native.InitPlayersInventory);
            if (inventoryPrefix == null || inventoryPatches?.Prefixes == null ||
                inventoryPatches.Prefixes.Count(patch => patch != null &&
                    Equals(patch.PatchMethod, inventoryPrefix)) != 1)
            {
                error = "the exact native InitPlayersInventory return observer is not installed";
                return false;
            }
            if (!ValidateInstalledNativePayloadGraph(out error)) return false;
            error = string.Empty;
            return true;
        }

        private static bool TryResolveShapes(
            out NativeCampaignBootstrapIngress.NativeShapes native,
            out string error)
        {
            lock (ShapeGate)
            {
                if (shapes != null &&
                    NativeCampaignBootstrapIngress.TryResolveSupportedShapes(
                        out NativeCampaignBootstrapIngress.NativeShapes current,
                        out error) &&
                    current.OnNewGame.Equals(shapes.OnNewGame) &&
                    current.CreateNewSave.Equals(shapes.CreateNewSave) &&
                    current.FirstTimerCallback.Equals(shapes.FirstTimerCallback))
                {
                    native = current;
                    error = string.Empty;
                    return true;
                }
                if (!NativeCampaignBootstrapIngress.TryResolveSupportedShapes(
                        out native, out error))
                {
                    shapes = null;
                    return false;
                }
                shapes = native;
                return true;
            }
        }

        internal static bool IsNativePayloadCaptureSupported(out string error)
        {
            bool supported = IsInstalledNativePayloadPatchGraphCurrent(out string graphError);
            if (!supported && !string.IsNullOrEmpty(graphError))
            {
                error = graphError;
                return false;
            }
            error = supported ? string.Empty : (nativePayloadFenceFailure ??
                "one or more exact native initial-payload fences are unavailable") +
                " [action=" + nativePayloadActionFenceSupported +
                ", save=" + nativePayloadSaveFenceSupported +
                ", delayed=" + nativePayloadDelayedActionFenceSupported +
                ", delayTarget=" + nativePayloadDelayTargetSupported +
                ", delayCallsite=" + nativePayloadDelayCallsiteFenceSupported +
                ", writerTarget=" + nativePayloadWriterTargetSupported + "]";
            return supported;
        }

        /// <summary>
        /// Validates the complete finite native callback and constructor patch
        /// table without minting or changing the sticky payload pin. Entry and
        /// timer boundaries use this before allowing the next native effect.
        /// </summary>
        internal static bool IsInstalledNativePayloadPatchGraphCurrent(out string error)
        {
            if (!nativePayloadActionFenceSupported || !nativePayloadSaveFenceSupported ||
                !nativePayloadDelayedActionFenceSupported ||
                !nativePayloadDelayTargetSupported ||
                !nativePayloadDelayCallsiteFenceSupported ||
                !nativePayloadWriterTargetSupported)
            {
                error = nativePayloadFenceFailure ??
                    "one or more exact native initial-payload fences are unavailable";
                return false;
            }

            MethodBase[] pinnedTargets;
            Type[] pinnedNoInitializerTypes;
            string pinnedFingerprint;
            string pinnedOwnerId;
            lock (NativePayloadPatchGraphGate)
            {
                pinnedTargets = nativePayloadPatchGraphTargets;
                pinnedNoInitializerTypes = nativePayloadPatchGraphNoInitializerTypes;
                pinnedFingerprint = nativePayloadPatchGraphFingerprint;
                pinnedOwnerId = nativePayloadPatchGraphOwnerId;
            }

            if (pinnedFingerprint == null)
            {
                if (!ValidateInstalledNativePayloadGraph(out error, out _))
                    return false;
            }
            else
            {
                // Native method/constructor shape admission is immutable for
                // the loaded game image. At callback fences, re-read only the
                // live Harmony registrations on the retained exact targets;
                // do not rebuild Cecil/IL evidence for every captured WGO.
                if (pinnedTargets == null || pinnedNoInitializerTypes == null ||
                    string.IsNullOrWhiteSpace(pinnedOwnerId) ||
                    !TryBuildNativePayloadPatchGraphFingerprint(pinnedOwnerId,
                        pinnedTargets, pinnedNoInitializerTypes,
                        out string currentFingerprint) ||
                    !string.Equals(pinnedFingerprint, currentFingerprint,
                        StringComparison.Ordinal))
                {
                    error = "the installed native callback graph changed after payload custody was pinned";
                    return false;
                }

                // Retained metadata is safe to reuse, but the backing images
                // and loaded dependency identity set remain revocable. Keep
                // this check on the post-pin fast path used by later Attempts
                // before their first timer, when no payload owner exists yet.
                if (!NativeCampaignBootstrapCoordinator
                        .IsCachedNativePayloadConstructionImageCurrent(out error))
                    return false;
            }

            error = string.Empty;
            return true;
        }

        /// <summary>Requires both an established pin and the unchanged graph.</summary>
        internal static bool IsPinnedNativePayloadPatchGraphCurrent(out string error)
        {
            lock (NativePayloadPatchGraphGate)
            {
                if (nativePayloadPatchGraphFingerprint == null)
                {
                    error = "the exact native callback graph has not been pinned to an Attempt";
                    return false;
                }
            }
            return IsInstalledNativePayloadPatchGraphCurrent(out error);
        }

        internal static bool TryPinInstalledNativePayloadPatchGraph(out string error)
        {
            if (!nativePayloadActionFenceSupported || !nativePayloadSaveFenceSupported ||
                !nativePayloadDelayedActionFenceSupported ||
                !nativePayloadDelayTargetSupported ||
                !nativePayloadDelayCallsiteFenceSupported ||
                !nativePayloadWriterTargetSupported)
            {
                error = nativePayloadFenceFailure ??
                    "one or more exact native initial-payload fences are unavailable";
                return false;
            }

            bool alreadyPinned;
            lock (NativePayloadPatchGraphGate)
                alreadyPinned = nativePayloadPatchGraphFingerprint != null;
            if (alreadyPinned)
                return IsInstalledNativePayloadPatchGraphCurrent(out error);

            if (!ValidateInstalledNativePayloadGraph(out error,
                    out string currentFingerprint, out MethodBase[] currentTargets,
                    out Type[] currentNoInitializerTypes))
                return false;

            if (currentTargets == null || currentTargets.Length == 0 ||
                !TryGetInstalledOwner(currentTargets[0], "Prefixes",
                    PatchMethod(typeof(NativeCampaignBootstrapPatches),
                        "OnNewGame_Prefix"), out string currentOwnerId))
            {
                error = "the native bootstrap graph owner could not be retained with its validated target snapshot";
                return false;
            }

            lock (NativePayloadPatchGraphGate)
            {
                if (nativePayloadPatchGraphFingerprint == null)
                {
                    nativePayloadPatchGraphFingerprint = currentFingerprint;
                    nativePayloadPatchGraphTargets = currentTargets;
                    nativePayloadPatchGraphNoInitializerTypes =
                        currentNoInitializerTypes;
                    nativePayloadPatchGraphOwnerId = currentOwnerId;
                }
                else if (!string.Equals(nativePayloadPatchGraphFingerprint,
                             currentFingerprint, StringComparison.Ordinal))
                {
                    error = "the installed native callback graph changed after payload custody was pinned";
                    return false;
                }
            }

            if (!IsInstalledNativePayloadPatchGraphCurrent(out error)) return false;

            error = string.Empty;
            return true;
        }

        /// <summary>
        /// Cached TargetMethods/transpiler flags only describe discovery. This
        /// check proves that every refusal-critical hook is still registered
        /// on its exact native target under the same Harmony owner as the
        /// bootstrap entry prefix. It is intentionally repeatable at native
        /// callback boundaries so removing a required patch revokes capture.
        /// </summary>
        private static bool ValidateInstalledNativePayloadGraph(out string error)
        {
            return ValidateInstalledNativePayloadGraph(out error, out _, out _, out _);
        }

        private static bool ValidateInstalledNativePayloadGraph(out string error,
            out string graphFingerprint)
        {
            return ValidateInstalledNativePayloadGraph(out error,
                out graphFingerprint, out _, out _);
        }

        private static bool ValidateInstalledNativePayloadGraph(out string error,
            out string graphFingerprint, out MethodBase[] pinnedTargets,
            out Type[] noInitializerTypes)
        {
            return ValidateInstalledNativePayloadGraph(false, null, out error,
                out graphFingerprint, out pinnedTargets, out noInitializerTypes);
        }

        private static bool ValidateInstalledNativePayloadGraph(bool h1,
            NativeBootstrapH1SerializerClosureReceipt h1SerializerClosure,
            out string error, out string graphFingerprint,
            out MethodBase[] pinnedTargets, out Type[] noInitializerTypes)
        {
            graphFingerprint = null;
            pinnedTargets = null;
            noInitializerTypes = null;
            error = "the exact native payload Harmony graph is not installed";
            try
            {
                if (!TryResolveShapes(out var bootstrap, out error))
                    return false;
                NativeCampaignBootstrapIngress.NativePayloadShapes payload;
                if (h1)
                {
                    if (h1SerializerClosure == null ||
                        !NativeBootstrapH1SerializerClosureAdmission.IsCurrent(
                            h1SerializerClosure, out error) ||
                        !NativeCampaignBootstrapCoordinator.TryResolveNativePayloadH1Shapes(
                            out payload, out _, out _, out error))
                        return false;
                }
                else if (!TryResolveNativePayloadShapes(out payload, out error))
                    return false;

                Type outer = typeof(NativeCampaignBootstrapPatches);
                Type action = outer.GetNestedType("NativeInitialActionPatch", Members);
                Type save = outer.GetNestedType("NativeInitialSavePatch", Members);
                Type delay = outer.GetNestedType("NativeInitialDelayPatch", Members);
                Type allocator = outer.GetNestedType("NativeInitialDelayedActionPatch", Members);
                Type writer = outer.GetNestedType("NativeInitialSlotWriterPatch", Members);

                MethodInfo anchor = PatchMethod(outer, "OnNewGame_Prefix");
                if (anchor == null || !TryGetInstalledOwner(bootstrap.OnNewGame,
                        "Prefixes", anchor, out string ownerId))
                {
                    error = "the native bootstrap entry prefix has no unique installed owner";
                    return false;
                }

                Type capture = typeof(CheckpointNativeCapturePatches);
                Type manualWrite = typeof(ManualSaveNativeWritePatches);
                Type receivedMapTimer = typeof(ReceivedSaveNativeMapTimerPatches);
                Type startupTimer = typeof(NativeStartupTimerCallbackPatch);
                Type filenamePatches = typeof(GetNewSlotFilenamePatches);
                MethodInfo nativeToJson = typeof(SaveSlotData).GetMethod("ToJSON", Members);
                // Two save observers outside the bootstrap: one times each save
                // ("[SaveTiming]"), the other drops cached file answers when the game
                // writes a save. Neither skips the native call or changes its result
                // (void prefixes, finalizers that return the same exception), so both
                // belong to the reviewed graph. They are found by name in this
                // assembly: a build without one cannot install it either.
                MethodInfo timingSavePrefix = ObserverPatchMethod(
                    "GraveyardKeeperCoop.Patches.SaveTimingPatches", "SaveGame_Prefix");
                MethodInfo timingWritePrefix = ObserverPatchMethod(
                    "GraveyardKeeperCoop.Patches.SaveTimingPatches", "SaveSlotInfoAndData_Prefix");
                MethodInfo timingWriteFinalizer = ObserverPatchMethod(
                    "GraveyardKeeperCoop.Patches.SaveTimingPatches", "SaveSlotInfoAndData_Finalizer");
                MethodInfo cacheWritePrefix = ObserverPatchMethod(
                    "GraveyardKeeperCoop.Multiplayer.Persistence.PersistenceHotPathNativeSavePatches",
                    "SaveSlotInfoAndData_Prefix");
                MethodInfo cacheWriteFinalizer = ObserverPatchMethod(
                    "GraveyardKeeperCoop.Multiplayer.Persistence.PersistenceHotPathNativeSavePatches",
                    "SaveSlotInfoAndData_Finalizer");
                Type create = outer.GetNestedType("CreateNewSavePatch", Members);
                Type firstTimer = outer.GetNestedType("FirstTimerPatch", Members);
                Type inventory = outer.GetNestedType("InitPlayersInventoryPatch", Members);
                const BindingFlags InstanceMembers = BindingFlags.Instance |
                    BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags ClosureConstructorMembers = InstanceMembers |
                    BindingFlags.DeclaredOnly;
                MethodBase[] constructionTargets;
                Type[] noTypeInitializerTargets;
                MethodBase[] h1SerializerGenericDefinitions = null;
                MethodInfo h1SerializerTranspiler = null;
                MethodBase h1SerializerAdapterTarget = null;
                if (h1)
                {
                    if (!TryGetNativeH1ConstructionPatchTargets(
                            payload.H1ConstructionBacking, h1SerializerClosure,
                            out constructionTargets, out noTypeInitializerTargets,
                            out h1SerializerGenericDefinitions,
                            out h1SerializerAdapterTarget,
                            out h1SerializerTranspiler, out error))
                        return false;
                }
                else if (!TryGetNativeConstructionPatchTargets(
                             payload.ConstructionGraph, typeof(GameSave).Assembly,
                             out constructionTargets, out noTypeInitializerTargets,
                             out error)) return false;

                MethodBase itemStringConstructor = typeof(Item).GetConstructor(
                    InstanceMembers, null, new[] { typeof(string) }, null);
                if (itemStringConstructor == null ||
                    itemStringConstructor.DeclaringType?.Assembly != typeof(GameSave).Assembly)
                {
                    error = "the retained one-argument Item constructor is unavailable in the native assembly";
                    return false;
                }

                MethodBase gameSaveConstructor = typeof(GameSave).GetConstructor(
                    InstanceMembers, null, Type.EmptyTypes, null);
                MethodBase[] bootstrapNoPatchTargets =
                {
                    h1 ? null : gameSaveConstructor,
                    typeof(SaveSlotData).GetConstructor(InstanceMembers, null,
                        Type.EmptyTypes, null),
                    payload.Bootstrap.OnNewGameCompletion.DeclaringType.GetConstructor(
                        ClosureConstructorMembers, null, Type.EmptyTypes, null),
                    payload.Bootstrap.FirstTimerCallback.DeclaringType.GetConstructor(
                        ClosureConstructorMembers, null, Type.EmptyTypes, null),
                    payload.SaveGameDelayedAction.DeclaringType.GetConstructor(
                        ClosureConstructorMembers, null, Type.EmptyTypes, null),
                    payload.DelayTimerCallback.DeclaringType.GetConstructor(
                        ClosureConstructorMembers, null, Type.EmptyTypes, null),
                    payload.DelayTimerCallback,
                    payload.Bootstrap.ActionTryInvoke,
                    h1 ? null : itemStringConstructor
                };
                MethodBase[] noPatchTargets = bootstrapNoPatchTargets
                    .Where(target => target != null)
                    .Concat(constructionTargets)
                    .Concat(h1SerializerGenericDefinitions ??
                        Array.Empty<MethodBase>()).ToArray();
                if (!TryResolveNativeBootstrapMapCaptureTargets(
                        out MethodBase[] mapCaptureTargets,
                        out MethodInfo[] mapCaptureGuards, out error))
                    return false;

                string mismatch = null;
                bool Exact(string label, MethodBase target, MethodInfo[] prefixes,
                    MethodInfo[] postfixes, MethodInfo[] transpilers, MethodInfo[] finalizers)
                {
                    if (HasExactOwnedPatchGraph(target, ownerId, prefixes, postfixes,
                            transpilers, finalizers))
                        return true;
                    mismatch = mismatch ?? label + " " + DescribeInstalledPatches(target);
                    return false;
                }

                bool exact =
                    Exact("OnNewGame", bootstrap.OnNewGame,
                        new[] { anchor,
                            typeof(SaveSystemPatches).GetMethod("OnNewGame_Prefix", Members),
                            typeof(SaveSlotsMenuWorldGenerationActivationPatch).GetMethod(
                                "OnNewGame_Prefix", Members) },
                        new[] { PatchMethod(outer, "OnNewGame_Postfix") },
                        Array.Empty<MethodInfo>(),
                        new[] { PatchMethod(outer, "OnNewGame_Finalizer") }) &&
                    Exact("CreateNewSave", bootstrap.CreateNewSave,
                        new[] { PatchMethod(create, "Prefix"),
                            typeof(CampaignSaveManifestPatches).GetMethod(
                                "CreateNewSave_Prefix", Members) },
                        new[] { PatchMethod(create, "Postfix") },
                        new[] { PatchMethod(create, "Transpiler") },
                        new[] { PatchMethod(create, "Finalizer") }) &&
                    Exact("first timer callback", bootstrap.FirstTimerCallback,
                        Array.Empty<MethodInfo>(), Array.Empty<MethodInfo>(),
                        new[] { PatchMethod(firstTimer, "Transpiler") },
                        Array.Empty<MethodInfo>()) &&
                    Exact("InitPlayersInventory", bootstrap.InitPlayersInventory,
                        new[] { PatchMethod(inventory, "Prefix") },
                        new[] { PatchMethod(inventory, "Postfix") },
                        h1 ? new[] { PatchMethod(inventory, "Transpiler") } :
                            Array.Empty<MethodInfo>(),
                        new[] { PatchMethod(inventory, "Finalizer") }) &&
                    Exact("new-game completion", payload.Bootstrap.OnNewGameCompletion,
                        Array.Empty<MethodInfo>(), Array.Empty<MethodInfo>(),
                        new[] { PatchMethod(action, "Transpiler") },
                        Array.Empty<MethodInfo>()) &&
                    Exact("SaveGame", payload.SaveGame,
                        WithObserverPatches(new[] { PatchMethod(save, "Prefix"),
                            capture.GetMethod("SaveGame_Prefix", Members),
                            typeof(CampaignSaveManifestPatches).GetMethod(
                                "SaveGame_Prefix", Members) }, timingSavePrefix),
                        new[] { PatchMethod(save, "Postfix") },
                        new[] { PatchMethod(save, "Transpiler") },
                        new[] { PatchMethod(save, "Finalizer"),
                            capture.GetMethod("SaveGame_Finalizer", Members) }) &&
                    Exact("DelayByOneFrame", payload.DelayByOneFrame,
                        new[] { PatchMethod(delay, "Prefix") },
                        new[] { PatchMethod(delay, "Postfix") },
                        new[] { PatchMethod(delay, "Transpiler") },
                        new[] { PatchMethod(delay, "Finalizer") }) &&
                    Exact("SaveGame delayed action", payload.SaveGameDelayedAction,
                        Array.Empty<MethodInfo>(), Array.Empty<MethodInfo>(),
                        new[] { PatchMethod(allocator, "Transpiler") },
                        Array.Empty<MethodInfo>()) &&
                    Exact("SaveSlotInfoAndData", payload.SaveSlotInfoAndData,
                        WithObserverPatches(new[] { PatchMethod(writer, "Prefix"),
                            capture.GetMethod("SaveSlotInfoAndData_Prefix", Members),
                            manualWrite.GetMethod("SaveSlotInfoAndData_Prefix", Members) },
                            timingWritePrefix, cacheWritePrefix),
                        Array.Empty<MethodInfo>(), Array.Empty<MethodInfo>(),
                        WithObserverPatches(new[] { capture.GetMethod("SaveSlotInfoAndData_Finalizer", Members),
                            manualWrite.GetMethod("SaveSlotInfoAndData_Finalizer", Members) },
                            timingWriteFinalizer, cacheWriteFinalizer)) &&
                    Exact("SaveSlotData.ToJSON", nativeToJson,
                        new[] { capture.GetMethod("SlotToJson_Prefix", Members) },
                        Array.Empty<MethodInfo>(), Array.Empty<MethodInfo>(),
                        new[] { capture.GetMethod("SlotToJson_Finalizer", Members) }) &&
                    Exact("AddTimer", payload.AddTimer,
                        new[] { receivedMapTimer.GetMethod("AddTimer_Prefix", Members),
                            startupTimer.GetMethod("Prefix", Members) },
                        new[] { receivedMapTimer.GetMethod("AddTimer_Postfix", Members) },
                        Array.Empty<MethodInfo>(),
                        new[] { receivedMapTimer.GetMethod("AddTimer_Finalizer", Members) }) &&
                    Exact("GetNewSlotFilename", payload.GetNewSlotFilename,
                        new[] { filenamePatches.GetMethod("Prefix", Members) },
                        Array.Empty<MethodInfo>(), Array.Empty<MethodInfo>(),
                        Array.Empty<MethodInfo>()) &&
                    (HasExactNativeBootstrapMapCaptureGraph(ownerId,
                        mapCaptureTargets, mapCaptureGuards) ||
                        Missed(ref mismatch, "the map-capture graph")) &&
                    HasNoPatchesOnAll(noPatchTargets, ref mismatch);
                if (h1)
                {
                    Type h1Patch = outer.GetNestedType("H1GameSaveConstructorPatch", Members);
                    MethodInfo h1GameSaveTranspiler = PatchMethod(h1Patch, "Transpiler");
                    exact = exact && gameSaveConstructor != null &&
                        h1GameSaveConstructorRewriteSupported &&
                        h1InventoryRewriteSupported &&
                        Exact("GameSave constructor", gameSaveConstructor,
                            Array.Empty<MethodInfo>(), Array.Empty<MethodInfo>(),
                            new[] { h1GameSaveTranspiler }, Array.Empty<MethodInfo>()) &&
                        h1SerializerAdapterTarget != null &&
                        h1SerializerTranspiler != null &&
                        Exact("H1 serializer adapter", h1SerializerAdapterTarget,
                            Array.Empty<MethodInfo>(), Array.Empty<MethodInfo>(),
                            new[] { h1SerializerTranspiler }, Array.Empty<MethodInfo>());
                }
                if (!exact)
                {
                    error = "the installed native callback graph is incomplete, has an unexpected patch, or its patch metadata no longer matches the exact owner set" +
                        (mismatch == null ? string.Empty : " (first difference: " + mismatch + ")");
                    return false;
                }

                // The timing observer runs first (priority 900), so its clock also
                // covers the refusal prefixes; it never skips the save.
                if (!HasRefusalCriticalSaveGamePrefixOrder(payload.SaveGame,
                        ownerId, WithObserverPatches(new MethodInfo[0], timingSavePrefix)
                            .Concat(new[] { PatchMethod(save, "Prefix"),
                                capture.GetMethod("SaveGame_Prefix", Members),
                                typeof(CampaignSaveManifestPatches).GetMethod(
                                    "SaveGame_Prefix", Members) }).ToArray()))
                {
                    error = "the installed native SaveGame prefixes do not retain the required bootstrap, capture, and manifest refusal order";
                    return false;
                }

                if (!HasExactSortedPrefixOrder(payload.AddTimer, ownerId,
                        receivedMapTimer.GetMethod("AddTimer_Prefix", Members),
                        startupTimer.GetMethod("Prefix", Members)))
                {
                    error = "the installed AddTimer prefixes do not retain the exact received-map then startup order";
                    return false;
                }

                MethodBase[] graphTargets = new MethodBase[]
                {
                    bootstrap.OnNewGame,
                    bootstrap.CreateNewSave,
                    bootstrap.FirstTimerCallback,
                    bootstrap.InitPlayersInventory,
                    payload.Bootstrap.OnNewGameCompletion,
                    payload.SaveGame,
                    payload.DelayByOneFrame,
                    payload.SaveGameDelayedAction,
                    payload.SaveSlotInfoAndData,
                    nativeToJson,
                    payload.AddTimer,
                    payload.GetNewSlotFilename
                }.Concat(noPatchTargets).ToArray();
                graphTargets = graphTargets.Concat(mapCaptureTargets).ToArray();
                if (h1)
                {
                    MethodInfo adaptedInventorySize = typeof(Item).GetMethod(
                        "SetInventorySize", Members, null, new[] { typeof(int) }, null);
                    MethodInfo adaptedSetParam = typeof(Item).GetMethod("SetParam",
                        Members, null, new[] { typeof(string), typeof(float) }, null);
                    MethodInfo adaptedResourceSet = typeof(GameRes).GetMethod("Set",
                        Members, null, new[] { typeof(string), typeof(float) }, null);
                    MethodInfo adaptedHealthSetter = typeof(Item).GetProperty("hp",
                        Members)?.GetSetMethod(true);
                    ConstructorInfo adaptedInventoryConstructor = typeof(Item).GetConstructor(
                        InstanceMembers, null, new[] { typeof(string) }, null);
                    ConstructorInfo adaptedEmptyConstructor = typeof(Item).GetConstructor(
                        InstanceMembers, null, Type.EmptyTypes, null);
                    if (adaptedInventorySize == null || adaptedSetParam == null ||
                        adaptedResourceSet == null || adaptedHealthSetter == null ||
                        adaptedInventoryConstructor == null || adaptedEmptyConstructor == null)
                    {
                        error = "the exact H1 bypassed inventory callsite identities are unavailable";
                        return false;
                    }
                    graphTargets = graphTargets.Concat(new MethodBase[]
                    {
                        h1SerializerAdapterTarget,
                        h1SerializerTranspiler,
                        gameSaveConstructor,
                        adaptedEmptyConstructor,
                        adaptedInventoryConstructor,
                        adaptedInventorySize,
                        adaptedSetParam,
                        adaptedResourceSet,
                        adaptedHealthSetter
                    }).ToArray();
                }
                string currentFingerprint;
                bool fingerprintBuilt = h1
                    ? TryBuildNativePayloadH1PatchGraphFingerprint(ownerId,
                        graphTargets, noTypeInitializerTargets,
                        out currentFingerprint)
                    : TryBuildNativePayloadPatchGraphFingerprint(ownerId,
                        graphTargets, noTypeInitializerTargets,
                        out currentFingerprint);
                if (!fingerprintBuilt)
                {
                    error = "the installed native callback metadata could not be pinned";
                    return false;
                }

                if (!h1)
                {
                    lock (NativePayloadPatchGraphGate)
                    {
                        if (nativePayloadPatchGraphFingerprint != null &&
                            !string.Equals(nativePayloadPatchGraphFingerprint,
                                currentFingerprint, StringComparison.Ordinal))
                        {
                            error = "the installed native callback graph changed after payload custody was pinned";
                            return false;
                        }
                    }
                }

                graphFingerprint = currentFingerprint;
                pinnedTargets = graphTargets;
                noInitializerTypes = noTypeInitializerTargets;
                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                error = "the installed native payload patch graph could not be inspected: " +
                    exception.GetType().Name;
                return false;
            }
        }

        private static bool TryGetNativeConstructionPatchTargets(
            NativeBootstrapNativeConstructionGraph graph, Assembly nativeAssembly,
            out MethodBase[] noPatchMethods, out Type[] noInitializerTypes,
            out string error)
        {
            noPatchMethods = null;
            noInitializerTypes = null;
            error = "the immutable native construction graph is unavailable";
            if (graph == null || nativeAssembly == null ||
                graph.ExecutableNativeMethods == null ||
                graph.TrustedEngineMethods == null ||
                graph.TypesWithoutTypeInitializer == null ||
                graph.PresentNativeTypeInitializers == null ||
                graph.ExecutableNativeMethods.Count != 21 ||
                graph.TrustedEngineMethods.Count != 2 ||
                graph.TypesWithoutTypeInitializer.Count != 13 ||
                graph.PresentNativeTypeInitializers.Count != 2)
                return false;

            MethodBase[] executable = graph.ExecutableNativeMethods.ToArray();
            MethodBase[] trustedEngine = graph.TrustedEngineMethods.ToArray();
            Type[] absentInitializers = graph.TypesWithoutTypeInitializer.ToArray();
            MethodBase[] presentInitializers = graph.PresentNativeTypeInitializers.ToArray();
            if (executable.Any(method => method == null || method.DeclaringType == null ||
                    method.DeclaringType.Assembly != nativeAssembly ||
                    method.GetMethodBody() == null) ||
                executable.Distinct().Count() != executable.Length ||
                trustedEngine.Any(method => method == null || method.DeclaringType == null ||
                    method.DeclaringType.Assembly == nativeAssembly ||
                    method.GetMethodBody() == null) ||
                trustedEngine.Distinct().Count() != trustedEngine.Length ||
                absentInitializers.Any(type => type == null || type.Assembly != nativeAssembly ||
                    type.TypeInitializer != null) ||
                absentInitializers.Distinct().Count() != absentInitializers.Length ||
                presentInitializers.Any(method => method == null ||
                    !method.IsStatic || method.Name != ".cctor" ||
                    !executable.Contains(method)) ||
                presentInitializers.Distinct().Count() != presentInitializers.Length)
            {
                error = "the reviewed construction method or initializer identity set changed";
                return false;
            }

            noPatchMethods = executable.Concat(trustedEngine).ToArray();
            if (noPatchMethods.Distinct().Count() != noPatchMethods.Length)
            {
                noPatchMethods = null;
                error = "the reviewed construction method set contains duplicate identities";
                return false;
            }
            noInitializerTypes = absentInitializers;
            error = string.Empty;
            return true;
        }

        private static bool TryResolveNativeBootstrapMapCaptureTargets(
            out MethodBase[] targets, out MethodInfo[] guards, out string error)
        {
            targets = null;
            guards = null;
            error = "the guarded native bootstrap map-capture methods are unavailable";
            Type patchType = typeof(CampaignMapManifestPatches);
            MethodBase saveMap = typeof(SerializableGameMap).GetMethod(
                "SaveSceneToMe", Members, null, new[] { typeof(bool) }, null);
            MethodBase serializeWgo = typeof(SerializableWGO).GetMethod(
                "FromWGO", Members, null, new[] { typeof(WorldGameObject) }, null);
            MethodBase serializeSpawner = typeof(MobSpawner).GetMethod(
                "ToSerializable", Members, null, Type.EmptyTypes, null);
            MethodInfo[] techDropMethods = typeof(SerializedTechPointDrop)
                .GetMethods(Members).Where(method => method.Name ==
                    "FromTechPointDrop").ToArray();
            MethodBase initializeHp = typeof(WorldGameObject).GetMethod(
                "SetParam", Members, null,
                new[] { typeof(string), typeof(float) }, null);
            MethodInfo[] expectedGuards =
            {
                patchType.GetMethod("SaveSceneToMe_Prefix", Members),
                patchType.GetMethod("FromWGO_Prefix", Members),
                patchType.GetMethod("CaptureSpawner_Prefix", Members),
                patchType.GetMethod("CaptureTechPoint_Prefix", Members),
                patchType.GetMethod("CaptureInitialHp_Prefix", Members)
            };
            if (saveMap == null || serializeWgo == null || serializeSpawner == null ||
                techDropMethods.Length != 1 || initializeHp == null ||
                expectedGuards.Any(method => method == null))
            {
                error = "one or more exact native map-capture target or guard methods are missing or ambiguous" +
                    " (saveMap=" + (saveMap != null) +
                    ", serializeWgo=" + (serializeWgo != null) +
                    ", serializeSpawner=" + (serializeSpawner != null) +
                    ", techDropMethodCount=" + techDropMethods.Length +
                    ", initializeHp=" + (initializeHp != null) +
                    ", guards=" + string.Join(",", expectedGuards.Select(
                        method => method != null ? method.Name : "<missing>")) + ")";
                return false;
            }

            targets = new[] { saveMap, serializeWgo, serializeSpawner,
                techDropMethods[0], initializeHp };
            guards = expectedGuards;
            if (targets.Distinct().Count() != targets.Length)
            {
                targets = null;
                guards = null;
                error = "the guarded native map-capture target set contains duplicate identities";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool HasExactNativeBootstrapMapCaptureGraph(string ownerId,
            MethodBase[] targets, MethodInfo[] guards)
        {
            if (targets == null || targets.Length != 5 || guards == null ||
                guards.Length != 5 || targets.Any(target => target == null) ||
                guards.Any(guard => guard == null))
                return false;

            Type parameterPatch = typeof(PlayerParamSyncPatches);
            Type mapCapturePatch = typeof(CampaignMapManifestPatches);
            MethodInfo diagnosticMapPostfix = typeof(SaveDiagnosticPatches)
                .GetMethod("SaveSceneToMe_Postfix", Members);
            MethodInfo mapCapturePostfix = mapCapturePatch.GetMethod(
                "SaveSceneToMe_Postfix", Members);
            MethodInfo mapCaptureFinalizer = mapCapturePatch.GetMethod(
                "SaveSceneToMe_Finalizer", Members);
            MethodInfo playerParameterPrefix = parameterPatch.GetMethod(
                "SetParam_StringFloat_Prefix", Members);
            MethodInfo observerReplayPrefix = typeof(ObserverReplayFlowPatches)
                .GetMethod("WorldSetParam_Prefix", Members);
            MethodInfo playerParameterPostfix = parameterPatch.GetMethod(
                "SetParam_StringFloat_Postfix", Members);
            MethodInfo sceneWriteParameterPostfix = typeof(SceneWriteFamilyPatches)
                .GetMethod("SetWGOParam_Postfix", Members, null,
                    new[] { typeof(WorldGameObject), typeof(string),
                        typeof(float) }, null);
            MethodInfo playerParameterFinalizer = parameterPatch.GetMethod(
                "SetParam_StringFloat_Finalizer", Members);

            return HasExactOwnedPatchGraph(targets[0], ownerId,
                    new[] { guards[0] },
                    new[] { diagnosticMapPostfix, mapCapturePostfix },
                    Array.Empty<MethodInfo>(), new[] { mapCaptureFinalizer }) &&
                HasExactOwnedPatchGraph(targets[1], ownerId,
                    new[] { guards[1] }, Array.Empty<MethodInfo>(),
                    Array.Empty<MethodInfo>(), Array.Empty<MethodInfo>()) &&
                HasExactOwnedPatchGraph(targets[2], ownerId,
                    new[] { guards[2] }, Array.Empty<MethodInfo>(),
                    Array.Empty<MethodInfo>(), Array.Empty<MethodInfo>()) &&
                HasExactOwnedPatchGraph(targets[3], ownerId,
                    new[] { guards[3] }, Array.Empty<MethodInfo>(),
                    Array.Empty<MethodInfo>(), Array.Empty<MethodInfo>()) &&
                HasExactOwnedPatchGraph(targets[4], ownerId,
                    new[] { guards[4], playerParameterPrefix,
                        observerReplayPrefix },
                    new[] { playerParameterPostfix,
                        sceneWriteParameterPostfix }, Array.Empty<MethodInfo>(),
                    new[] { playerParameterFinalizer }) &&
                HasExactSortedPrefixOrder(targets[0], ownerId, guards[0]) &&
                HasExactSortedPrefixOrder(targets[1], ownerId, guards[1]) &&
                HasExactSortedPrefixOrder(targets[2], ownerId, guards[2]) &&
                HasExactSortedPrefixOrder(targets[3], ownerId, guards[3]) &&
                HasExactSortedPrefixOrder(targets[4], ownerId, guards[4],
                    playerParameterPrefix, observerReplayPrefix);
        }

        private static bool TryBuildNativePayloadPatchGraphFingerprint(string ownerId,
            MethodBase[] targets, Type[] typesWithoutInitializer,
            out string fingerprint)
        {
            return TryBuildNativePayloadPatchGraphFingerprint(ownerId, targets,
                typesWithoutInitializer, false, out fingerprint);
        }

        private static bool TryBuildNativePayloadH1PatchGraphFingerprint(
            string ownerId, MethodBase[] targets, Type[] typesWithoutInitializer,
            out string fingerprint)
        {
            return TryBuildNativePayloadPatchGraphFingerprint(ownerId, targets,
                typesWithoutInitializer, true, out fingerprint);
        }

        private static bool TryBuildNativePayloadH1PatchGraphFingerprint(
            string ownerId, MethodBase[] targets, Type[] typesWithoutInitializer,
            out string fingerprint, out NativePayloadH1PatchGraphSnapshot snapshot)
        {
            return TryBuildNativePayloadPatchGraphFingerprint(ownerId, targets,
                typesWithoutInitializer, true, out fingerprint, out snapshot);
        }

        private static bool TryBuildNativePayloadPatchGraphFingerprint(string ownerId,
            MethodBase[] targets, Type[] typesWithoutInitializer,
            bool includeH1GenericMethodIdentity, out string fingerprint)
        {
            return TryBuildNativePayloadPatchGraphFingerprint(ownerId, targets,
                typesWithoutInitializer, includeH1GenericMethodIdentity,
                out fingerprint, out _);
        }

        private static bool TryBuildNativePayloadPatchGraphFingerprint(string ownerId,
            MethodBase[] targets, Type[] typesWithoutInitializer,
            bool includeH1GenericMethodIdentity, out string fingerprint,
            out NativePayloadH1PatchGraphSnapshot h1Snapshot)
        {
            fingerprint = null;
            h1Snapshot = null;
            if (string.IsNullOrWhiteSpace(ownerId) || targets == null ||
                targets.Any(target => target == null) || typesWithoutInitializer == null ||
                typesWithoutInitializer.Any(type => type == null))
                return false;

            string[] roles =
            {
                "Prefixes", "Postfixes", "Transpilers", "Finalizers", "ILManipulators"
            };
            var builder = new StringBuilder();
            PatchFingerprintEntry[][][] capturedRoleEntries =
                includeH1GenericMethodIdentity
                    ? new PatchFingerprintEntry[targets.Length][][]
                    : null;
            MethodInfo[][] capturedPrefixOrders = includeH1GenericMethodIdentity
                ? new MethodInfo[targets.Length][]
                : null;
            AppendFingerprintPart(builder, "native-payload-owner");
            AppendFingerprintPart(builder, ownerId);
            for (int targetIndex = 0; targetIndex < targets.Length; targetIndex++)
            {
                MethodBase target = targets[targetIndex];
                if (includeH1GenericMethodIdentity)
                {
                    capturedRoleEntries[targetIndex] =
                        new PatchFingerprintEntry[roles.Length][];
                    capturedPrefixOrders[targetIndex] = Array.Empty<MethodInfo>();
                }
                AppendFingerprintPart(builder, target.Module.ModuleVersionId.ToString("N"));
                AppendFingerprintPart(builder, target.MetadataToken.ToString(
                    System.Globalization.CultureInfo.InvariantCulture));
                if (includeH1GenericMethodIdentity &&
                    !AppendH1GenericMethodIdentity(builder, target))
                    return false;
                object patchInfo = Harmony.GetPatchInfo(target);
                for (int roleIndex = 0; roleIndex < roles.Length; roleIndex++)
                {
                    string role = roles[roleIndex];
                    AppendFingerprintPart(builder, role);
                    object[] patches = GetPatchEntries(patchInfo, role)?
                        .ToArray() ?? Array.Empty<object>();
                    var entries = new List<PatchFingerprintEntry>();
                    foreach (object patch in patches)
                    {
                        MethodInfo method = ReadPatchMethod(patch);
                        string patchOwner = ReadPatchOwner(patch);
                        if (method == null || !TryReadPatchInt(patch, "index",
                                out int index) || index < 0 ||
                            !TryReadPatchInt(patch, "priority", out int priority) ||
                            !TryReadPatchStringArray(patch, "before", out string[] before) ||
                            !TryReadPatchStringArray(patch, "after", out string[] after))
                            return false;

                        entries.Add(new PatchFingerprintEntry(index, method, patchOwner,
                            priority, before, after));
                    }

                    if (string.Equals(role, "Prefixes", StringComparison.Ordinal))
                    {
                        Patch[] sortedInput = patches.OfType<Patch>().ToArray();
                        if (sortedInput.Length != patches.Length) return false;
                        MethodInfo[] effectiveOrder = PatchProcessor
                            .GetSortedPatchMethods(target, sortedInput).ToArray();
                        AppendFingerprintPart(builder, "effective-prefix-order");
                        AppendFingerprintPart(builder, effectiveOrder.Length.ToString(
                            System.Globalization.CultureInfo.InvariantCulture));
                        foreach (MethodInfo method in effectiveOrder)
                        {
                            if (method == null) return false;
                            AppendFingerprintPart(builder,
                                method.Module.ModuleVersionId.ToString("N"));
                            AppendFingerprintPart(builder, method.MetadataToken.ToString(
                                System.Globalization.CultureInfo.InvariantCulture));
                        }
                        if (includeH1GenericMethodIdentity)
                            capturedPrefixOrders[targetIndex] = effectiveOrder;
                    }

                    AppendFingerprintPart(builder, entries.Count.ToString(
                        System.Globalization.CultureInfo.InvariantCulture));
                    foreach (var entry in entries.OrderBy(entry => entry.Index))
                    {
                        AppendFingerprintPart(builder,
                            entry.Method.Module.ModuleVersionId.ToString("N"));
                        AppendFingerprintPart(builder, entry.Method.MetadataToken.ToString(
                            System.Globalization.CultureInfo.InvariantCulture));
                        AppendFingerprintPart(builder, entry.Owner);
                        AppendFingerprintPart(builder, entry.Priority.ToString(
                            System.Globalization.CultureInfo.InvariantCulture));
                        AppendFingerprintPart(builder, entry.Index.ToString(
                            System.Globalization.CultureInfo.InvariantCulture));
                        AppendFingerprintValues(builder, entry.Before);
                        AppendFingerprintValues(builder, entry.After);
                    }
                    if (includeH1GenericMethodIdentity)
                        capturedRoleEntries[targetIndex][roleIndex] = entries.ToArray();
                    AppendFingerprintPart(builder, "end-role");
                }
                AppendFingerprintPart(builder, "end-target");
            }

            AppendFingerprintPart(builder, "types-without-initializer");
            AppendFingerprintPart(builder, typesWithoutInitializer.Length.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
            foreach (Type type in typesWithoutInitializer)
            {
                if (type.TypeInitializer != null) return false;
                AppendFingerprintPart(builder, type.Assembly.FullName);
                AppendFingerprintPart(builder, type.Module.ModuleVersionId.ToString("N"));
                AppendFingerprintPart(builder, type.MetadataToken.ToString(
                    System.Globalization.CultureInfo.InvariantCulture));
                AppendFingerprintPart(builder, type.FullName);
                AppendFingerprintPart(builder, "static-initializer-absent");
            }

            fingerprint = builder.ToString();
            if (includeH1GenericMethodIdentity)
                h1Snapshot = new NativePayloadH1PatchGraphSnapshot(ownerId,
                    fingerprint, targets, typesWithoutInitializer,
                    capturedRoleEntries, capturedPrefixOrders);
            return true;
        }

        private static bool AppendH1GenericMethodIdentity(StringBuilder builder,
            MethodBase target)
        {
            if (builder == null || target == null) return false;
            if (!(target is MethodInfo method) || !method.IsGenericMethod)
            {
                AppendFingerprintPart(builder, "not-generic-method");
                return true;
            }

            MethodInfo definition;
            Type[] arguments;
            try
            {
                definition = method.GetGenericMethodDefinition();
                arguments = method.GetGenericArguments();
            }
            catch (Exception) { return false; }
            if (definition == null || arguments == null || arguments.Length == 0 ||
                (!method.IsGenericMethodDefinition && method.ContainsGenericParameters) ||
                !ReferenceEquals(definition.Module, method.Module) ||
                definition.MetadataToken != method.MetadataToken)
                return false;

            AppendFingerprintPart(builder, method.IsGenericMethodDefinition
                ? "generic-method-definition" : "closed-generic-method-use");
            AppendH1TypeIdentity(builder, method.DeclaringType);
            AppendFingerprintPart(builder, definition.Module.ModuleVersionId.ToString("N"));
            AppendFingerprintPart(builder, definition.MetadataToken.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
            AppendFingerprintPart(builder, arguments.Length.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
            foreach (Type argument in arguments)
            {
                if (argument == null) return false;
                if (argument.IsGenericParameter)
                {
                    AppendFingerprintPart(builder, "generic-parameter");
                    AppendFingerprintPart(builder, argument.Name);
                    AppendFingerprintPart(builder,
                        argument.GenericParameterPosition.ToString(
                            System.Globalization.CultureInfo.InvariantCulture));
                    AppendFingerprintPart(builder,
                        ((int)argument.GenericParameterAttributes).ToString(
                            System.Globalization.CultureInfo.InvariantCulture));
                }
                else
                {
                    if (argument.ContainsGenericParameters) return false;
                    AppendFingerprintPart(builder, "closed-type-argument");
                    AppendH1TypeIdentity(builder, argument);
                }
            }
            return true;
        }

        private static void AppendH1TypeIdentity(StringBuilder builder, Type type)
        {
            if (builder == null || type == null)
                throw new ArgumentNullException(type == null ? nameof(type) : nameof(builder));
            AppendFingerprintPart(builder, type.Assembly.FullName);
            AppendFingerprintPart(builder, type.Module.ModuleVersionId.ToString("N"));
            AppendFingerprintPart(builder, type.MetadataToken.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
            AppendFingerprintPart(builder, type.AssemblyQualifiedName ?? type.FullName ??
                type.Name);
        }

        private static void AppendFingerprintPart(StringBuilder builder, string value)
        {
            value = value ?? string.Empty;
            builder.Append(value.Length.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
            builder.Append(':');
            builder.Append(value);
        }

        private static void AppendFingerprintValues(StringBuilder builder,
            IEnumerable<string> values)
        {
            string[] ordered = values.OrderBy(value => value,
                StringComparer.Ordinal).ToArray();
            AppendFingerprintPart(builder, ordered.Length.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
            foreach (string value in ordered) AppendFingerprintPart(builder, value);
        }

        private static MethodInfo PatchMethod(Type patchType, string methodName) =>
            patchType?.GetMethod(methodName, Members);

        private static bool TryGetInstalledOwner(MethodBase target, string role,
            MethodInfo patchMethod, out string ownerId)
        {
            ownerId = null;
            if (target == null || patchMethod == null) return false;
            object patchInfo = Harmony.GetPatchInfo(target);
            IEnumerable<object> patches = GetPatchEntries(patchInfo, role);
            if (patches == null) return false;
            object[] matches = patches.Where(patch =>
                Equals(ReadPatchMethod(patch), patchMethod)).ToArray();
            if (matches.Length != 1) return false;
            ownerId = ReadPatchOwner(matches[0]);
            return !string.IsNullOrWhiteSpace(ownerId);
        }

        private static bool HasExactOwnedPatchSet(MethodBase target, string role,
            string ownerId, params MethodInfo[] expectedMethods)
        {
            if (target == null || string.IsNullOrWhiteSpace(role) ||
                string.IsNullOrWhiteSpace(ownerId) || expectedMethods == null)
                return false;
            IEnumerable<object> patches = GetPatchEntries(Harmony.GetPatchInfo(target), role);
            if (patches == null) return false;
            object[] actualMethods = patches.ToArray();
            if (actualMethods.Length != expectedMethods.Length ||
                expectedMethods.Any(method => method == null) ||
                expectedMethods.Distinct().Count() != expectedMethods.Length)
                return false;

            var remaining = new HashSet<MethodInfo>(expectedMethods);
            var indexes = new HashSet<int>();
            foreach (object patch in actualMethods)
            {
                MethodInfo method = ReadPatchMethod(patch);
                if (method == null || !remaining.Remove(method) ||
                    !string.Equals(ReadPatchOwner(patch), ownerId,
                        StringComparison.Ordinal) ||
                    !HasExpectedPatchMetadata(patch, method, out int index) ||
                    !indexes.Add(index))
                    return false;
            }
            return remaining.Count == 0;
        }

        private static bool HasExactOwnedPatchGraph(MethodBase target, string ownerId,
            MethodInfo[] prefixes, MethodInfo[] postfixes, MethodInfo[] transpilers,
            MethodInfo[] finalizers) =>
            HasExactOwnedPatchSet(target, "Prefixes", ownerId, prefixes) &&
            HasExactOwnedPatchSet(target, "Postfixes", ownerId, postfixes) &&
            HasExactOwnedPatchSet(target, "Transpilers", ownerId, transpilers) &&
            HasExactOwnedPatchSet(target, "Finalizers", ownerId, finalizers) &&
            HasExactOwnedPatchSet(target, "ILManipulators", ownerId,
                Array.Empty<MethodInfo>());

        /// <summary>
        /// A save observer patch method in this assembly, or null when this build
        /// has no such type or method (it then cannot be installed either).
        /// </summary>
        private static MethodInfo ObserverPatchMethod(string typeName, string methodName) =>
            typeof(NativeCampaignBootstrapPatches).Assembly.GetType(typeName, false)
                ?.GetMethod(methodName, Members);

        private static MethodInfo[] WithObserverPatches(MethodInfo[] reviewed,
            params MethodInfo[] observers) =>
            reviewed.Concat(observers.Where(observer => observer != null)).ToArray();

        private static bool Missed(ref string mismatch, string label)
        {
            mismatch = mismatch ?? label;
            return false;
        }

        private static bool HasNoPatchesOnAll(MethodBase[] targets, ref string mismatch)
        {
            foreach (MethodBase target in targets)
            {
                if (HasNoInstalledPatchGraph(target)) continue;
                mismatch = mismatch ?? "a method that must stay unpatched " +
                    DescribeInstalledPatches(target);
                return false;
            }
            return true;
        }

        /// <summary>
        /// The target and every patch installed on it, for a refusal line:
        /// "Type.Method [Prefixes: Owner Type.Method@priority, ...]".
        /// </summary>
        private static string DescribeInstalledPatches(MethodBase target)
        {
            if (target == null) return "(missing target)";
            var text = new StringBuilder();
            text.Append(target.DeclaringType?.Name).Append('.').Append(target.Name);
            try
            {
                object patchInfo = Harmony.GetPatchInfo(target);
                if (patchInfo == null) return text.Append(" [no patches]").ToString();
                string[] roles =
                {
                    "Prefixes", "Postfixes", "Transpilers", "Finalizers", "ILManipulators"
                };
                foreach (string role in roles)
                {
                    object[] patches = GetPatchEntries(patchInfo, role)?.ToArray() ??
                        Array.Empty<object>();
                    if (patches.Length == 0) continue;
                    text.Append(" [").Append(role).Append(':');
                    foreach (object entry in patches)
                    {
                        MethodInfo method = ReadPatchMethod(entry);
                        text.Append(' ').Append(ReadPatchOwner(entry) ?? "?").Append(' ')
                            .Append(method?.DeclaringType?.Name ?? "?").Append('.')
                            .Append(method?.Name ?? "?").Append('@')
                            .Append(TryReadPatchInt(entry, "priority", out int priority)
                                ? priority.ToString(System.Globalization.CultureInfo.InvariantCulture)
                                : "?");
                    }
                    text.Append(']');
                }
            }
            catch (Exception ex)
            {
                text.Append(" [patches unreadable: ").Append(ex.GetType().Name).Append(']');
            }
            return text.ToString();
        }

        private static bool HasNoInstalledPatchGraph(MethodBase target)
        {
            if (target == null) return false;
            object patchInfo = Harmony.GetPatchInfo(target);
            if (patchInfo == null) return true;
            string[] roles =
            {
                "Prefixes", "Postfixes", "Transpilers", "Finalizers", "ILManipulators"
            };
            foreach (string role in roles)
            {
                IEnumerable<object> patches = GetPatchEntries(patchInfo, role);
                if (patches == null || patches.Any()) return false;
            }
            return true;
        }

        private static bool HasRefusalCriticalSaveGamePrefixOrder(MethodBase target,
            string ownerId, params MethodInfo[] expectedOrder)
        {
            if (target == null || string.IsNullOrWhiteSpace(ownerId) ||
                expectedOrder == null || expectedOrder.Length == 0 ||
                expectedOrder.Any(method => method == null))
                return false;

            object[] installed = GetPatchEntries(Harmony.GetPatchInfo(target),
                "Prefixes")?.ToArray() ?? Array.Empty<object>();
            var patches = new Patch[installed.Length];
            for (int index = 0; index < installed.Length; index++)
            {
                if (!(installed[index] is Patch patch) ||
                    !string.Equals(ReadPatchOwner(patch), ownerId,
                        StringComparison.Ordinal))
                    return false;
                patches[index] = patch;
            }

            MethodInfo[] actualOrder = PatchProcessor.GetSortedPatchMethods(target,
                patches).ToArray();
            return actualOrder.SequenceEqual(expectedOrder);
        }

        private static bool HasExactSortedPrefixOrder(MethodBase target,
            string ownerId, params MethodInfo[] expectedOrder) =>
            HasRefusalCriticalSaveGamePrefixOrder(target, ownerId, expectedOrder);

        private static bool HasExpectedPatchMetadata(object patch, MethodInfo method,
            out int index)
        {
            index = -1;
            if (!TryReadPatchInt(patch, "priority", out int priority) ||
                !TryReadPatchInt(patch, "index", out index) || index < 0 ||
                !TryReadPatchStringArray(patch, "before", out string[] before) ||
                !TryReadPatchStringArray(patch, "after", out string[] after) ||
                !TryGetExpectedPriority(method, out int expectedPriority) ||
                !TryGetExpectedHarmonyIds(method, "HarmonyBefore", out string[] expectedBefore) ||
                !TryGetExpectedHarmonyIds(method, "HarmonyAfter", out string[] expectedAfter))
                return false;

            return priority == expectedPriority &&
                before.OrderBy(value => value, StringComparer.Ordinal)
                    .SequenceEqual(expectedBefore.OrderBy(value => value,
                        StringComparer.Ordinal), StringComparer.Ordinal) &&
                after.OrderBy(value => value, StringComparer.Ordinal)
                    .SequenceEqual(expectedAfter.OrderBy(value => value,
                        StringComparer.Ordinal), StringComparer.Ordinal);
        }

        private static bool TryGetExpectedPriority(MethodInfo method, out int priority)
        {
            priority = Priority.Normal;
            if (method == null) return false;

            var attributes = new List<CustomAttributeData>();
            attributes.AddRange(method.CustomAttributes.Where(attribute =>
                attribute.AttributeType.Name == "HarmonyPriority"));
            for (Type type = method.DeclaringType; type != null;
                type = type.DeclaringType)
                attributes.AddRange(type.CustomAttributes.Where(attribute =>
                    attribute.AttributeType.Name == "HarmonyPriority"));

            if (attributes.Count == 0) return true;
            if (attributes.Count != 1 ||
                attributes[0].ConstructorArguments.Count != 1 ||
                !(attributes[0].ConstructorArguments[0].Value is int declaredPriority))
                return false;

            priority = declaredPriority;
            return true;
        }

        private static bool TryGetExpectedHarmonyIds(MethodInfo method,
            string attributeName, out string[] ids)
        {
            ids = Array.Empty<string>();
            if (method == null || string.IsNullOrWhiteSpace(attributeName)) return false;

            var result = new List<string>();
            var members = new List<MemberInfo> { method };
            for (Type type = method.DeclaringType; type != null;
                type = type.DeclaringType)
                members.Add(type);

            foreach (MemberInfo member in members)
            {
                foreach (CustomAttributeData attribute in
                    CustomAttributeData.GetCustomAttributes(member).Where(attribute =>
                        attribute.AttributeType.Name == attributeName))
                {
                    if (attribute.ConstructorArguments.Count != 1 ||
                        !(attribute.ConstructorArguments[0].Value is
                            IEnumerable<CustomAttributeTypedArgument> values))
                        return false;
                    foreach (CustomAttributeTypedArgument value in values)
                    {
                        if (!(value.Value is string id) ||
                            string.IsNullOrWhiteSpace(id))
                            return false;
                        result.Add(id);
                    }
                }
            }

            ids = result.ToArray();
            return true;
        }

        private static bool TryReadPatchInt(object patch, string name, out int value)
        {
            value = 0;
            object member = ReadPatchMember(patch, name);
            if (!(member is int parsed)) return false;
            value = parsed;
            return true;
        }

        private static bool TryReadPatchStringArray(object patch, string name,
            out string[] values)
        {
            values = Array.Empty<string>();
            if (!TryReadPatchMember(patch, name, out object member)) return false;
            if (member == null) return true;
            if (!(member is string[] parsed) ||
                parsed.Any(value => string.IsNullOrWhiteSpace(value)))
                return false;
            values = parsed;
            return true;
        }

        private static bool TryReadPatchMember(object patch, string name,
            out object value)
        {
            value = null;
            if (patch == null || string.IsNullOrWhiteSpace(name)) return false;
            Type type = patch.GetType();
            if (type == typeof(Patch) && TryReadHarmonyPatchMember(
                    (Patch)patch, name, out value))
                return true;
            FieldInfo field = type.GetField(name, Members);
            if (field != null)
            {
                value = field.GetValue(patch);
                return true;
            }

            PropertyInfo property = type.GetProperty(name, Members);
            if (property == null) return false;
            value = property.GetValue(patch, null);
            return true;
        }

        private static readonly string[] NativePayloadPatchShapeRoles =
        {
            "Prefixes", "Postfixes", "Transpilers", "Finalizers", "ILManipulators"
        };

        private static readonly object[] NativePayloadPatchShapeRoleMarkers =
        {
            new object(), new object(), new object(), new object(), new object()
        };

        /// <summary>
        /// The exact Harmony patch objects (and their methods) on each target,
        /// role by role, in list order. Harmony replaces a target's patch
        /// lists on every patch and unpatch and keeps a patch's owner,
        /// priority and order for its life, so an unchanged shape means the
        /// patch graph the full proofs read is unchanged. Null when it cannot
        /// be read, which never lets a recent proof stand.
        /// </summary>
        internal static object[] CaptureNativePayloadPatchShape(MethodBase[] targets)
        {
            if (targets == null) return null;
            try
            {
                var shape = new List<object>(targets.Length * 8);
                for (int targetIndex = 0; targetIndex < targets.Length; targetIndex++)
                {
                    MethodBase target = targets[targetIndex];
                    if (target == null) return null;
                    shape.Add(target);
                    object patchInfo = Harmony.GetPatchInfo(target);
                    for (int roleIndex = 0;
                        roleIndex < NativePayloadPatchShapeRoles.Length; roleIndex++)
                    {
                        shape.Add(NativePayloadPatchShapeRoleMarkers[roleIndex]);
                        IEnumerable<object> entries = GetPatchEntries(patchInfo,
                            NativePayloadPatchShapeRoles[roleIndex]);
                        if (entries == null) continue;
                        foreach (object patch in entries)
                        {
                            MethodInfo method = ReadPatchMethod(patch);
                            if (method == null) return null;
                            shape.Add(patch);
                            shape.Add(method);
                        }
                    }
                }
                return shape.ToArray();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static IEnumerable<object> GetPatchEntries(object patchInfo,
            string role)
        {
            if (patchInfo == null || string.IsNullOrWhiteSpace(role)) return null;
            object value = null;
            if (patchInfo.GetType() != typeof(HarmonyLib.Patches) ||
                !TryReadHarmonyPatchRole((HarmonyLib.Patches)patchInfo, role,
                    out value))
            {
                Type type = patchInfo.GetType();
                MemberInfo member = type.GetField(role, Members);
                if (member == null) member = type.GetProperty(role, Members);
                value = member is FieldInfo field ? field.GetValue(patchInfo) :
                    member is PropertyInfo property ?
                        property.GetValue(patchInfo, null) : null;
            }
            if (!(value is System.Collections.IEnumerable enumerable)) return null;
            var result = new List<object>();
            foreach (object item in enumerable) if (item != null) result.Add(item);
            return result;
        }

        private static MethodInfo ReadPatchMethod(object patch)
        {
            object value = ReadPatchMember(patch, "PatchMethod");
            return value as MethodInfo;
        }

        private static string ReadPatchOwner(object patch) =>
            ReadPatchMember(patch, "owner") as string ??
            ReadPatchMember(patch, "Owner") as string;

        private static object ReadPatchMember(object patch, string name)
        {
            if (patch == null) return null;
            Type type = patch.GetType();
            if (type == typeof(Patch) && TryReadHarmonyPatchMember(
                    (Patch)patch, name, out object value))
                return value;
            FieldInfo field = type.GetField(name, Members);
            if (field != null) return field.GetValue(patch);
            PropertyInfo property = type.GetProperty(name, Members);
            return property?.GetValue(patch, null);
        }

        private static bool TryReadHarmonyPatchMember(Patch patch, string name,
            out object value)
        {
            value = null;
            if (patch == null) return false;
            switch (name)
            {
                case "PatchMethod": value = patch.PatchMethod; return true;
                case "index": value = patch.index; return true;
                case "owner": value = patch.owner; return true;
                case "priority": value = patch.priority; return true;
                case "before": value = patch.before; return true;
                case "after": value = patch.after; return true;
                default: return false;
            }
        }

        private static bool TryReadHarmonyPatchRole(HarmonyLib.Patches patchInfo,
            string role, out object value)
        {
            value = null;
            if (patchInfo == null) return false;
            switch (role)
            {
                case "Prefixes": value = patchInfo.Prefixes; return true;
                case "Postfixes": value = patchInfo.Postfixes; return true;
                case "Transpilers": value = patchInfo.Transpilers; return true;
                case "Finalizers": value = patchInfo.Finalizers; return true;
                case "ILManipulators": value = patchInfo.ILManipulators; return true;
                default: return false;
            }
        }

        private static bool TryResolveNativePayloadShapes(
            out NativeCampaignBootstrapIngress.NativePayloadShapes native,
            out string error)
        {
            if (!NativeCampaignBootstrapCoordinator.TryGetNativePayloadShapesSnapshot(
                    out native, out _, out error))
            {
                nativePayloadFenceFailure = error;
                return false;
            }
            return true;
        }

        /// <summary>
        /// Patch target discovery only. Preserve the strict legacy shape path;
        /// when its modeled compiler form does not match, the versioned H1
        /// backing resolver may identify the exact installed targets so their
        /// separately gated transpilers can run. This does not mint or replace
        /// the legacy executable graph or the H1 admission/pin.
        /// </summary>
        private static bool TryResolveNativePayloadPatchShapes(
            out NativeCampaignBootstrapIngress.NativePayloadShapes native,
            out string error)
        {
            if (TryResolveNativePayloadShapes(out native, out error))
                return true;

            string legacyError = error;
            if (NativeCampaignBootstrapCoordinator.TryResolveNativePayloadH1Shapes(
                    out native, out _, out _, out string h1Error))
            {
                error = string.Empty;
                return true;
            }

            native = null;
            error = string.IsNullOrEmpty(legacyError) ? h1Error :
                legacyError + "; exact H1 patch discovery failed: " + h1Error;
            return false;
        }

        private static MethodInfo CoordinatorMethod(string name, params Type[] parameters)
        {
            return typeof(NativeCampaignBootstrapCoordinator).GetMethod(name,
                BindingFlags.Static | BindingFlags.NonPublic, null, parameters, null);
        }

        private static bool IsCallTo(CodeInstruction instruction, MethodInfo method) =>
            instruction != null && (instruction.opcode == OpCodes.Call ||
                instruction.opcode == OpCodes.Callvirt) &&
            Equals(instruction.operand, method);

        private static bool IsExactNativeOriginalStream(
            IList<CodeInstruction> actual, MethodBase method, out string error)
        {
            error = "the Harmony transpiler input is not the exact retained native method body";
            if (actual == null || method == null ||
                !NativeCampaignBootstrapIngress.TryReadMemberInstructions(method,
                    out List<NativeCampaignBootstrapIngress.MemberInstruction> expected) ||
                expected.Count != actual.Count)
                return false;

            var indexByOffset = expected.Select((instruction, index) =>
                new { instruction.InstructionOffset, Index = index })
                .ToDictionary(row => row.InstructionOffset, row => row.Index);
            var branchTargetIndexes = new HashSet<int>();
            foreach (var instruction in expected)
                foreach (int target in instruction.BranchTargets)
                    if (!indexByOffset.TryGetValue(target, out int targetIndex))
                    {
                        error = "the original native branch target does not land on an instruction";
                        return false;
                    }
                    else branchTargetIndexes.Add(targetIndex);

            for (int index = 0; index < expected.Count; index++)
            {
                var source = expected[index];
                CodeInstruction candidate = actual[index];
                if (candidate == null ||
                    !EquivalentTranspilerOpcode(source.OpCode, candidate.opcode) ||
                    !EquivalentTranspilerOperand(source, candidate, actual,
                        indexByOffset) ||
                    candidate.labels.Count != (branchTargetIndexes.Contains(index) ? 1 : 0))
                {
                    error = "the native instruction stream changed at IL instruction " +
                        index + " (offset " + source.InstructionOffset + ", expected=" +
                        source.OpCode.Name + " operand=" + (source.Member ?? source.Operand ??
                            (object)source.StringLiteral ?? source.FloatLiteral?.ToString("R") ?? "<none>") +
                        ", actual=" + candidate.opcode.Name + " operand=" +
                        (candidate.operand ?? "<none>") + ", labels=" + candidate.labels.Count +")";
                    return false;
                }
            }

            if (!HasExactExceptionBlockStream(method, expected, actual))
            {
                error = "the native exception-handler boundary stream changed before payload interception";
                return false;
            }
            error = string.Empty;
            return true;
        }

        private static bool EquivalentTranspilerOpcode(OpCode source, OpCode actual)
        {
            if (source == actual) return true;
            string sourceName = source.Name;
            return !string.IsNullOrEmpty(sourceName) &&
                sourceName.EndsWith(".s", StringComparison.Ordinal) &&
                string.Equals(sourceName.Substring(0, sourceName.Length - 2),
                    actual.Name, StringComparison.Ordinal);
        }

        private static bool EquivalentTranspilerOperand(
            NativeCampaignBootstrapIngress.MemberInstruction source,
            CodeInstruction actual, IList<CodeInstruction> actualBody,
            IDictionary<int, int> indexByOffset)
        {
            if (source.BranchTargets.Length != 0)
            {
                if (source.BranchTargets.Length == 1 && actual.operand is Label label &&
                    indexByOffset.TryGetValue(source.BranchTargets[0],
                        out int targetIndex))
                    return actualBody[targetIndex].labels.Contains(label);
                if (actual.operand is Label[] labels &&
                    labels.Length == source.BranchTargets.Length)
                {
                    for (int index = 0; index < labels.Length; index++)
                        if (!indexByOffset.TryGetValue(source.BranchTargets[index],
                                out int target) ||
                            !actualBody[target].labels.Contains(labels[index]))
                            return false;
                    return true;
                }
                return false;
            }

            if (source.LocalIndex >= 0 &&
                (source.OpCode.OperandType == OperandType.ShortInlineVar ||
                 source.OpCode.OperandType == OperandType.InlineVar))
            {
                if (actual.operand is LocalBuilder local)
                    return local.LocalIndex == source.LocalIndex;
                return actual.operand is int localIndex &&
                    localIndex == source.LocalIndex;
            }
            if (source.Member != null)
                return Equals(source.Member, actual.operand);
            if (source.StringLiteral != null)
                return string.Equals(source.StringLiteral, actual.operand as string,
                    StringComparison.Ordinal);
            if (source.FloatLiteral.HasValue)
                return actual.operand is float value &&
                    value.Equals(source.FloatLiteral.Value);
            if (source.Operand != null)
                return IsEquivalentNumericOperand(source.Operand, actual.operand);
            return actual.operand == null;
        }

        private static bool IsEquivalentNumericOperand(object source,
            object actual)
        {
            if (source == null || actual == null) return source == actual;
            if (source is float sourceFloat)
                return actual is float actualFloat &&
                    sourceFloat.Equals(actualFloat);
            if (source is double sourceDouble)
                return actual is double actualDouble &&
                    sourceDouble.Equals(actualDouble);
            try
            {
                return Convert.ToDecimal(source,
                        System.Globalization.CultureInfo.InvariantCulture) ==
                    Convert.ToDecimal(actual,
                        System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Exception) { return false; }
        }

        private static bool HasExactExceptionBlockStream(MethodBase method,
            IList<NativeCampaignBootstrapIngress.MemberInstruction> source,
            IList<CodeInstruction> actual)
        {
            MethodBody body;
            try { body = method.GetMethodBody(); }
            catch (Exception) { return false; }
            if (body == null) return false;

            var expected = Enumerable.Range(0, source.Count)
                .Select(_ => new List<Tuple<ExceptionBlockType, Type>>()).ToArray();
            var groups = body.ExceptionHandlingClauses.Cast<
                    ExceptionHandlingClause>()
                .GroupBy(clause => new { clause.TryOffset, clause.TryLength })
                .Select(group => new
                {
                    group.Key.TryOffset,
                    group.Key.TryLength,
                    Clauses = group.ToArray(),
                    EndOffset = group.Max(clause =>
                        clause.HandlerOffset + clause.HandlerLength)
                }).ToArray();

            for (int index = 0; index < source.Count; index++)
            {
                int offset = source[index].InstructionOffset;
                foreach (var group in groups.Where(item => item.Clauses.Any(clause =>
                             clause.Flags != ExceptionHandlingClauseOptions.Filter &&
                             clause.HandlerOffset == offset))
                         .OrderByDescending(item => item.EndOffset))
                {
                    ExceptionHandlingClause clause = group.Clauses.Single(item =>
                        item.HandlerOffset == offset);
                    ExceptionBlockType block = clause.Flags ==
                            ExceptionHandlingClauseOptions.Clause
                        ? ExceptionBlockType.BeginCatchBlock
                        : clause.Flags == ExceptionHandlingClauseOptions.Finally
                            ? ExceptionBlockType.BeginFinallyBlock
                            : clause.Flags == ExceptionHandlingClauseOptions.Fault
                                ? ExceptionBlockType.BeginFaultBlock
                                : ExceptionBlockType.BeginExceptFilterBlock;
                    expected[index].Add(Tuple.Create(block,
                        block == ExceptionBlockType.BeginCatchBlock
                            ? clause.CatchType : null));
                }
                foreach (var group in groups.Where(item =>
                             item.TryOffset == offset)
                         .OrderByDescending(item => item.EndOffset))
                    expected[index].Add(Tuple.Create(
                        ExceptionBlockType.BeginExceptionBlock, (Type)null));
            }

            foreach (ExceptionHandlingClause clause in body.ExceptionHandlingClauses)
            {
                if (clause.Flags != ExceptionHandlingClauseOptions.Filter) continue;
                int filterIndex = source.ToList().FindIndex(instruction =>
                    instruction.InstructionOffset == clause.FilterOffset);
                if (filterIndex < 0) return false;
                expected[filterIndex].Add(Tuple.Create(
                    ExceptionBlockType.BeginExceptFilterBlock, (Type)null));
            }
            foreach (var group in groups)
            {
                int last = source.Select((instruction, index) => new
                    { instruction.InstructionOffset, Index = index })
                    .Where(item => item.InstructionOffset < group.EndOffset)
                    .Select(item => item.Index).DefaultIfEmpty(-1).Last();
                if (last < 0) return false;
                expected[last].Add(Tuple.Create(ExceptionBlockType.EndExceptionBlock,
                    (Type)null));
            }

            for (int index = 0; index < expected.Length; index++)
            {
                IList<ExceptionBlock> actualBlocks = actual[index].blocks;
                if (actualBlocks.Count != expected[index].Count) return false;
                for (int blockIndex = 0; blockIndex < expected[index].Count;
                     blockIndex++)
                    if (actualBlocks[blockIndex].blockType !=
                            expected[index][blockIndex].Item1 ||
                        actualBlocks[blockIndex].catchType !=
                            expected[index][blockIndex].Item2)
                        return false;
            }
            return true;
        }

        private static bool TryReplaceExact(IList<CodeInstruction> original,
            Func<CodeInstruction, bool> predicate, MethodInfo replacement,
            OpCode replacementOpcode, out IList<CodeInstruction> rewritten)
        {
            rewritten = original;
            if (original == null || predicate == null || replacement == null)
                return false;
            int[] matches = Enumerable.Range(0, original.Count)
                .Where(index => predicate(original[index])).ToArray();
            if (matches.Length != 1) return false;
            var result = original.Select(instruction =>
                new CodeInstruction(instruction)).ToList();
            CodeInstruction replaced = result[matches[0]];
            var call = new CodeInstruction(replacementOpcode, replacement);
            call.labels.AddRange(replaced.labels);
            call.blocks.AddRange(replaced.blocks);
            result[matches[0]] = call;
            rewritten = result;
            return true;
        }

        private static bool TryInsertPostCallFence(IList<CodeInstruction> original,
            Func<CodeInstruction, bool> predicate, MethodInfo fence,
            out IList<CodeInstruction> rewritten)
        {
            rewritten = original;
            if (original == null || predicate == null || fence == null ||
                fence.ReturnType != typeof(void) ||
                !fence.IsStatic || fence.GetParameters().Length != 1 ||
                fence.GetParameters()[0].ParameterType != typeof(string))
                return false;
            int[] matches = Enumerable.Range(0, original.Count)
                .Where(index => predicate(original[index])).ToArray();
            if (matches.Length != 1) return false;
            var result = original.Select(instruction =>
                new CodeInstruction(instruction)).ToList();
            int callIndex = matches[0];
            result.Insert(callIndex + 1, new CodeInstruction(OpCodes.Dup));
            result.Insert(callIndex + 2, new CodeInstruction(OpCodes.Call, fence));
            rewritten = result;
            return true;
        }

        private static bool TryRedirectExactWriterCallsite(
            IList<CodeInstruction> original, ILGenerator generator,
            Func<CodeInstruction, bool> predicate, MethodInfo nativeWriter,
            MethodInfo consumeAdapter, out IList<CodeInstruction> rewritten)
        {
            rewritten = original;
            if (original == null || generator == null || predicate == null ||
                nativeWriter == null || consumeAdapter == null ||
                !nativeWriter.IsPrivate || !nativeWriter.IsStatic ||
                nativeWriter.ReturnType != typeof(void) ||
                !nativeWriter.GetParameters().Select(parameter => parameter.ParameterType)
                    .SequenceEqual(new[] { typeof(SaveSlotData), typeof(GameSave),
                        typeof(PlatformSpecific.OnSaveCompleteDelegate) }) ||
                consumeAdapter.ReturnType != typeof(bool) ||
                !consumeAdapter.IsStatic ||
                !consumeAdapter.GetParameters().Select(parameter => parameter.ParameterType)
                    .SequenceEqual(new[] { typeof(SaveSlotData), typeof(GameSave),
                        typeof(PlatformSpecific.OnSaveCompleteDelegate) }))
                return false;

            int[] matches = Enumerable.Range(0, original.Count)
                .Where(index => predicate(original[index])).ToArray();
            if (matches.Length != 1) return false;

            LocalBuilder slot = generator.DeclareLocal(typeof(SaveSlotData));
            LocalBuilder save = generator.DeclareLocal(typeof(GameSave));
            LocalBuilder callback = generator.DeclareLocal(
                typeof(PlatformSpecific.OnSaveCompleteDelegate));
            Label skipOriginalWriter = generator.DefineLabel();

            var result = original.Select(instruction =>
                new CodeInstruction(instruction)).ToList();
            int index = matches[0];
            CodeInstruction call = result[index];
            var consume = new List<CodeInstruction>
            {
                new CodeInstruction(OpCodes.Stloc, callback),
                new CodeInstruction(OpCodes.Stloc, save),
                new CodeInstruction(OpCodes.Stloc, slot),
                new CodeInstruction(OpCodes.Ldloc, slot),
                new CodeInstruction(OpCodes.Ldloc, save),
                new CodeInstruction(OpCodes.Ldloc, callback),
                new CodeInstruction(OpCodes.Call, consumeAdapter),
                new CodeInstruction(OpCodes.Brtrue, skipOriginalWriter),
                new CodeInstruction(OpCodes.Ldloc, slot),
                new CodeInstruction(OpCodes.Ldloc, save),
                new CodeInstruction(OpCodes.Ldloc, callback)
            };
            consume.Add(call);
            consume[0].labels.AddRange(call.labels);
            consume[0].blocks.AddRange(call.blocks);
            call.labels.Clear();
            call.blocks.Clear();
            result.RemoveAt(index);
            result.InsertRange(index, consume);
            int originalCallIndex = index + consume.Count - 1;
            result.Insert(originalCallIndex + 1, new CodeInstruction(OpCodes.Nop));
            result[originalCallIndex + 1].labels.Add(skipOriginalWriter);
            rewritten = result;
            return true;
        }

        private static bool TryInjectFences(IList<CodeInstruction> original,
            ILGenerator generator, MethodBase method,
            out IList<CodeInstruction> rewritten, out string error,
            Func<MethodInfo, bool> shouldFence = null)
        {
            MethodInfo continueMethod = CoordinatorMethod(
                nameof(NativeCampaignBootstrapCoordinator.CanContinueCurrentNativeBoundary));
            bool result = NativeStartupControlFlowFence.TryInject(original,
                generator, method, continueMethod,
                called => called != null &&
                    (shouldFence == null || shouldFence(called)),
                called => called != null &&
                    (called.ReturnType == typeof(void) ||
                     (!called.ReturnType.IsByRef && !called.ReturnType.IsPointer &&
                      !called.ReturnType.ContainsGenericParameters)),
                requireFence: true, out rewritten);
            error = result ? string.Empty :
                "native bootstrap callback effects could not be fenced without changing their control flow";
            return result;
        }
    }
}
