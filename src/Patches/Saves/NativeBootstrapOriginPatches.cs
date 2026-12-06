using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using GraveyardKeeperCoop.Multiplayer;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GraveyardKeeperCoop.Patches
{
    /// <summary>
    /// Bounded adapter for the cold native World.player_default_pos producer.
    /// Unsupported bodies keep their original instruction objects and leave
    /// modern bootstrap origin unavailable.
    /// </summary>
    internal static class NativeBootstrapOriginPatches
    {
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly object InstallGate = new object();
        private static bool worldShapeEmitted;
        private static bool sceneShapeEmitted;
        private static string worldShapeFailure;
        private static string sceneShapeFailure;
        private static Harmony installedHarmony;

        internal static bool TryInstall(Harmony harmony, out string error)
        {
            error = "native world-origin observation could not be installed";
            if (harmony == null)
            {
                error = "native world-origin observation has no Harmony instance";
                NativeBootstrapOriginCustody.DisableAfterFailedInstall();
                return false;
            }

            lock (InstallGate)
            {
                if (ReferenceEquals(installedHarmony, harmony) &&
                    ValidateInstalled(out error))
                {
                    bool ready = NativeBootstrapOriginCustody.EnableAfterInstalledHooks();
                    if (!ready)
                        error = "native world-origin observer cannot be enabled after lifetime epoch exhaustion";
                    return ready;
                }

                if (!TryResolveTargets(out MethodInfo worldProducer,
                        out MethodInfo sceneCallback, out MethodInfo rootInitializer,
                        out MethodInfo guiInitializer, out error))
                {
                    NativeBootstrapOriginCustody.DisableAfterFailedInstall();
                    return false;
                }

                try
                {
                    worldShapeEmitted = false;
                    sceneShapeEmitted = false;
                    worldShapeFailure = null;
                    sceneShapeFailure = null;
                    harmony.Patch(worldProducer,
                        transpiler: PatchMethod(nameof(WorldProducerTranspiler)));
                    harmony.Patch(sceneCallback,
                        prefix: PatchMethod(nameof(SceneCallbackPrefix)),
                        transpiler: PatchMethod(nameof(SceneCallbackTranspiler)),
                        finalizer: PatchMethod(nameof(SceneCallbackFinalizer)));
                    harmony.Patch(rootInitializer,
                        prefix: PatchMethod(nameof(WorldRootPrefix)),
                        finalizer: PatchMethod(nameof(WorldRootFinalizer)));
                    harmony.Patch(guiInitializer,
                        prefix: PatchMethod(nameof(GuiScenePrefix)),
                        finalizer: PatchMethod(nameof(GuiSceneFinalizer)));

                    installedHarmony = harmony;
                    if (!ValidateInstalled(out error))
                    {
                        NativeBootstrapOriginCustody.DisableAfterFailedInstall();
                        return false;
                    }
                    if (!NativeBootstrapOriginCustody.EnableAfterInstalledHooks())
                    {
                        error = "native world-origin hooks were registered but lifetime tracking did not start";
                        NativeBootstrapOriginCustody.DisableAfterFailedInstall();
                        return false;
                    }
                    error = string.Empty;
                    return true;
                }
                catch (Exception exception)
                {
                    installedHarmony = null;
                    NativeBootstrapOriginCustody.DisableAfterFailedInstall();
                    error = "native world-origin observation installation failed: " + exception;
                    return false;
                }
            }
        }

        internal static bool ValidateInstalled(out string error)
        {
            error = "native world-origin observation is not fully installed";
            try
            {
                if (installedHarmony == null)
                {
                    error = "native world-origin Harmony instance is missing";
                    return false;
                }
                if (!worldShapeEmitted)
                {
                    error = "native World.FindAndRemovePlayerPrefab producer shape was refused" +
                        (string.IsNullOrEmpty(worldShapeFailure) ? string.Empty :
                            ": " + worldShapeFailure);
                    return false;
                }
                if (!sceneShapeEmitted)
                {
                    error = "native GameLoader.OnSceneLoaded callsite shape was refused" +
                        (string.IsNullOrEmpty(sceneShapeFailure) ? string.Empty :
                            ": " + sceneShapeFailure);
                    return false;
                }
                if (!TryResolveTargets(out MethodInfo worldProducer,
                        out MethodInfo sceneCallback, out MethodInfo rootInitializer,
                        out MethodInfo guiInitializer, out error))
                    return false;

                if (!SceneCallbackArgumentBindingMatches(sceneCallback))
                {
                    error = "native GameLoader.OnSceneLoaded Scene prefix binding changed";
                    return false;
                }

                if (!HasPatch(worldProducer, nameof(WorldProducerTranspiler), PatchKind.Transpiler) ||
                    !HasPatch(sceneCallback, nameof(SceneCallbackPrefix), PatchKind.Prefix) ||
                    !HasPatch(sceneCallback, nameof(SceneCallbackTranspiler), PatchKind.Transpiler) ||
                    !HasPatch(sceneCallback, nameof(SceneCallbackFinalizer), PatchKind.Finalizer) ||
                    !HasPatch(rootInitializer, nameof(WorldRootPrefix), PatchKind.Prefix) ||
                    !HasPatch(rootInitializer, nameof(WorldRootFinalizer), PatchKind.Finalizer) ||
                    !HasPatch(guiInitializer, nameof(GuiScenePrefix), PatchKind.Prefix) ||
                    !HasPatch(guiInitializer, nameof(GuiSceneFinalizer), PatchKind.Finalizer))
                {
                    error = "one or more exact native world-origin hooks are absent from Harmony";
                    return false;
                }

                error = string.Empty;
                return true;
            }
            catch (Exception exception)
            {
                error = "native world-origin hook validation failed: " +
                    exception.GetType().Name + ": " + exception.Message;
                return false;
            }
        }

        private enum PatchKind
        {
            Prefix,
            Transpiler,
            Finalizer
        }

        private static bool HasPatch(MethodBase target, string name, PatchKind kind)
        {
            HarmonyLib.Patches info = Harmony.GetPatchInfo(target);
            if (info == null) return false;
            MethodInfo expected = typeof(NativeBootstrapOriginPatches).GetMethod(name,
                BindingFlags.Static | BindingFlags.NonPublic);
            if (expected == null) return false;
            IEnumerable<Patch> patches = kind == PatchKind.Prefix ? info.Prefixes :
                kind == PatchKind.Transpiler ? info.Transpilers : info.Finalizers;
            return patches != null && patches.Count(patch => patch != null &&
                Equals(patch.PatchMethod, expected)) == 1;
        }

        private static bool SceneCallbackArgumentBindingMatches(MethodInfo target)
        {
            MethodInfo prefix = typeof(NativeBootstrapOriginPatches).GetMethod(
                nameof(SceneCallbackPrefix), BindingFlags.Static | BindingFlags.NonPublic);
            ParameterInfo[] nativeParameters = target?.GetParameters() ?? Array.Empty<ParameterInfo>();
            ParameterInfo[] prefixParameters = prefix?.GetParameters() ?? Array.Empty<ParameterInfo>();
            return nativeParameters.Length == 2 && prefixParameters.Length == 2 &&
                nativeParameters[0].ParameterType == typeof(Scene) &&
                nativeParameters[0].ParameterType == prefixParameters[0].ParameterType &&
                prefixParameters[0].Name == "__0";
        }

        private static HarmonyMethod PatchMethod(string name)
        {
            MethodInfo method = typeof(NativeBootstrapOriginPatches).GetMethod(name,
                BindingFlags.Static | BindingFlags.NonPublic);
            if (method == null) throw new MissingMethodException(
                typeof(NativeBootstrapOriginPatches).FullName, name);
            return new HarmonyMethod(method);
        }

        private static bool TryResolveTargets(out MethodInfo worldProducer,
            out MethodInfo sceneCallback, out MethodInfo rootInitializer,
            out MethodInfo guiInitializer, out string error)
        {
            worldProducer = typeof(World).GetMethod("FindAndRemovePlayerPrefab", Members,
                null, Type.EmptyTypes, null);
            sceneCallback = typeof(GameLoader).GetMethod("OnSceneLoaded", Members,
                null, new[] { typeof(Scene), typeof(LoadSceneMode) }, null);
            rootInitializer = typeof(World).GetMethod("InitWorldOnApplicationStart", Members,
                null, Type.EmptyTypes, null);
            guiInitializer = typeof(MainGame).GetMethod("InitGUIScene", Members,
                null, new[] { typeof(SceneDescription) }, null);

            bool valid = IsMethod(worldProducer, typeof(World),
                    "FindAndRemovePlayerPrefab", typeof(void), false, Type.EmptyTypes) &&
                IsMethod(sceneCallback, typeof(GameLoader), "OnSceneLoaded", typeof(void),
                    true, new[] { typeof(Scene), typeof(LoadSceneMode) }) &&
                IsMethod(rootInitializer, typeof(World), "InitWorldOnApplicationStart",
                    typeof(void), true, Type.EmptyTypes) &&
                IsMethod(guiInitializer, typeof(MainGame), "InitGUIScene", typeof(void),
                    false, new[] { typeof(SceneDescription) }) &&
                NativeMembersMatch();
            error = valid ? string.Empty :
                "the exact GameLoader, World, MainGame, or Unity producer metadata changed";
            return valid;
        }

        private static bool NativeMembersMatch()
        {
            FieldInfo positionSet = typeof(World).GetField("_player_default_pos_set",
                BindingFlags.Static | BindingFlags.NonPublic);
            FieldInfo position = typeof(World).GetField("_player_default_pos",
                BindingFlags.Static | BindingFlags.NonPublic);
            FieldInfo mainSingleton = typeof(MainGame).GetField("me", Members);
            FieldInfo mainWorld = typeof(MainGame).GetField("world", Members);
            FieldInfo mainWorldRoot = typeof(MainGame).GetField("world_root", Members);
            MethodInfo gameObjectGetter = typeof(Component).GetProperty("gameObject", Members)
                ?.GetGetMethod(true);
            MethodInfo transformGetter = typeof(GameObject).GetProperty("transform", Members)
                ?.GetGetMethod(true);
            MethodInfo localPositionGetter = typeof(Transform).GetProperty("localPosition", Members)
                ?.GetGetMethod(true);

            return IsField(positionSet, typeof(World), "_player_default_pos_set", typeof(bool), true) &&
                IsField(position, typeof(World), "_player_default_pos", typeof(Vector3), true) &&
                IsField(mainSingleton, typeof(MainGame), "me", typeof(MainGame), true) &&
                IsField(mainWorld, typeof(MainGame), "world", typeof(World), false) &&
                IsField(mainWorldRoot, typeof(MainGame), "world_root", typeof(Transform), false) &&
                IsMethod(gameObjectGetter, typeof(Component),
                    "get_gameObject", typeof(GameObject), false, Type.EmptyTypes) &&
                IsMethod(transformGetter, typeof(GameObject), "get_transform", typeof(Transform),
                    false, Type.EmptyTypes) &&
                IsMethod(localPositionGetter, typeof(Transform), "get_localPosition", typeof(Vector3),
                    false, Type.EmptyTypes);
        }

        private static bool IsMethod(MethodInfo method, Type declaringType, string name,
            Type returnType, bool isStatic, Type[] parameters)
        {
            return method != null && method.DeclaringType == declaringType &&
                method.Name == name && method.ReturnType == returnType &&
                method.IsStatic == isStatic && ParametersMatch(method, parameters);
        }

        private static bool ParametersMatch(MethodInfo method, Type[] expected)
        {
            ParameterInfo[] actual = method.GetParameters();
            if (actual.Length != expected.Length) return false;
            for (int i = 0; i < actual.Length; i++)
                if (actual[i].ParameterType != expected[i]) return false;
            return true;
        }

        private static bool IsField(FieldInfo field, Type declaringType,
            string name, Type fieldType, bool isStatic)
        {
            return field != null && field.DeclaringType == declaringType &&
                field.Name == name && field.FieldType == fieldType &&
                field.IsStatic == isStatic;
        }

        private static IEnumerable<CodeInstruction> WorldProducerTranspiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            List<CodeInstruction> original = instructions?.ToList();
            if (original == null)
            {
                worldShapeEmitted = false;
                return Enumerable.Empty<CodeInstruction>();
            }
            if (!TryRewriteWorldProducer(original, __originalMethod,
                    out List<CodeInstruction> rewritten))
            {
                worldShapeEmitted = false;
                return original;
            }
            worldShapeEmitted = true;
            worldShapeFailure = null;
            return rewritten;
        }

        private static bool TryRewriteWorldProducer(IList<CodeInstruction> original,
            MethodBase originalMethod, out List<CodeInstruction> rewritten)
        {
            rewritten = null;
            worldShapeFailure = "target metadata or full stack/EH analysis changed";
            if (original == null || !Equals(originalMethod,
                    typeof(World).GetMethod("FindAndRemovePlayerPrefab", Members,
                        null, Type.EmptyTypes, null)) ||
                !IsMethod(originalMethod as MethodInfo, typeof(World),
                    "FindAndRemovePlayerPrefab", typeof(void), false, Type.EmptyTypes) ||
                !NativeMembersMatch() ||
                !NativeStartupControlFlowFence.TryAnalyzeStack(original,
                    originalMethod, out int[] afterDepth))
                return false;

            MethodInfo gameObjectGetter = typeof(Component).GetProperty("gameObject", Members)
                ?.GetGetMethod(true);
            MethodInfo transformGetter = typeof(GameObject).GetProperty("transform", Members)
                ?.GetGetMethod(true);
            MethodInfo localPositionGetter = typeof(Transform).GetProperty("localPosition", Members)
                ?.GetGetMethod(true);
            FieldInfo flag = typeof(World).GetField("_player_default_pos_set",
                BindingFlags.Static | BindingFlags.NonPublic);
            FieldInfo position = typeof(World).GetField("_player_default_pos",
                BindingFlags.Static | BindingFlags.NonPublic);

            List<int> significant = SignificantIndices(original);
            List<int> flagLoads = FindFields(original, OpCodes.Ldsfld, flag);
            List<int> flagStores = FindFields(original, OpCodes.Stsfld, flag);
            List<int> positionStores = FindFields(original, OpCodes.Stsfld, position);
            List<int> componentGetters = FindCalls(original, gameObjectGetter);
            List<int> transformGetters = FindCalls(original, transformGetter);
            List<int> positionGetters = FindCalls(original, localPositionGetter);
            List<int> returns = Enumerable.Range(0, original.Count)
                .Where(index => original[index].opcode == OpCodes.Ret).ToList();

            worldShapeFailure = "producer field/getter counts changed";
            if (flagLoads.Count != 1 || flagStores.Count != 1 || positionStores.Count != 1 ||
                componentGetters.Count == 0 || transformGetters.Count != 1 ||
                positionGetters.Count != 1 || returns.Count == 0)
                return false;

            int flagLoad = flagLoads[0];
            int conditional = NextSignificant(significant, flagLoad);
            int flagStore = flagStores[0];
            int transformGetterIndex = transformGetters[0];
            int componentGetter = PreviousSignificant(significant, transformGetterIndex);
            int positionGetter = positionGetters[0];
            int positionStore = positionStores[0];
            int flagValue = PreviousSignificant(significant, flagStore);
            int componentLocal = PreviousSignificant(significant, componentGetter);
            int afterComponent = NextSignificant(significant, componentGetter);
            int afterTransform = NextSignificant(significant, transformGetterIndex);
            int afterPosition = NextSignificant(significant, positionGetter);

            worldShapeFailure = "producer false-branch, local receiver, or stack contract changed";
            if (conditional < 0 || flagValue < 0 || componentLocal < 0 ||
                !componentGetters.Contains(componentGetter) ||
                afterComponent != transformGetterIndex || afterTransform != positionGetter ||
                afterPosition != positionStore ||
                !IsBranchTrue(original[conditional].opcode) ||
                !IsLdcI4One(original[flagValue]) ||
                !IsLocalLoadOfType(original[componentLocal], originalMethod, typeof(PlayerComponent)) ||
                original[conditional].operand is not Label branchTarget ||
                !TryFindLabelIndex(original, branchTarget, out int branchTargetIndex) ||
                !(flagLoad < conditional && conditional < flagValue && flagValue < flagStore &&
                  flagStore < componentGetter && componentGetter < transformGetterIndex &&
                  transformGetterIndex < positionGetter && positionGetter < positionStore &&
                  positionStore < branchTargetIndex) ||
                afterDepth[conditional] != 0 || afterDepth[positionStore] != 0 ||
                afterDepth[returns[0]] != 0 ||
                !AllReturnsOutsideEh(original, returns))
                return false;

            // The true branch must skip the entire producer block. No alternate
            // branch may enter the injected observations or native stores.
            worldShapeFailure = "producer flag or injection region gained an alternate entry or EH boundary";
            for (int i = flagLoad; i <= positionStore; i++)
                if (original[i].labels.Count != 0 || original[i].blocks.Count != 0)
                    return false;

            worldShapeFailure = "native hook metadata or normal-return boundaries changed";
            MethodInfo beginWrite = Hook(nameof(NativeBootstrapOriginCustody.BeginNativeOriginWrite),
                Type.EmptyTypes);
            MethodInfo flagWritten = Hook(nameof(NativeBootstrapOriginCustody.ObserveNativeOriginFlagStore),
                Type.EmptyTypes);
            MethodInfo componentObserved = Hook(nameof(NativeBootstrapOriginCustody.ObserveSelectedComponent),
                typeof(PlayerComponent));
            MethodInfo gameObjectObserved = Hook(
                nameof(NativeBootstrapOriginCustody.ObserveNativeGameObject), typeof(GameObject));
            MethodInfo nativeTransformObserved = Hook(
                nameof(NativeBootstrapOriginCustody.ObserveNativeTransform), typeof(Transform));
            MethodInfo positionObserved = Hook(nameof(NativeBootstrapOriginCustody.ObserveNativeLocalPosition),
                typeof(Vector3));
            MethodInfo positionStored = Hook(nameof(NativeBootstrapOriginCustody.ObserveNativePositionStore),
                Type.EmptyTypes);
            MethodInfo bodyReturned = Hook(nameof(NativeBootstrapOriginCustody.ObserveNativeBodyNormalReturn),
                typeof(World));
            if (beginWrite == null || flagWritten == null || componentObserved == null ||
                gameObjectObserved == null || nativeTransformObserved == null ||
                positionObserved == null || positionStored == null || bodyReturned == null ||
                !IsStaticVoid(beginWrite) || !IsStaticVoid(flagWritten) ||
                !IsStaticVoid(componentObserved) || !IsStaticVoid(gameObjectObserved) ||
                !IsStaticVoid(nativeTransformObserved) || !IsStaticVoid(positionObserved) ||
                !IsStaticVoid(positionStored) || !IsStaticVoid(bodyReturned) ||
                returns.Any(index => original[index].labels.Count != 0 ||
                    original[index].blocks.Count != 0))
                return false;

            // Clone only after all metadata, control-flow, stack and EH checks
            // pass. Keeping insertions keyed to original indices avoids
            // changing their order when several native operations are adjacent.
            var before = new Dictionary<int, List<CodeInstruction>>();
            var after = new Dictionary<int, List<CodeInstruction>>();
            Add(before, flagValue, new CodeInstruction(OpCodes.Call, beginWrite));
            Add(after, flagStore, new CodeInstruction(OpCodes.Call, flagWritten));
            Add(before, componentGetter, new CodeInstruction(OpCodes.Dup),
                new CodeInstruction(OpCodes.Call, componentObserved));
            Add(after, componentGetter, new CodeInstruction(OpCodes.Dup),
                new CodeInstruction(OpCodes.Call, gameObjectObserved));
            Add(after, transformGetterIndex, new CodeInstruction(OpCodes.Dup),
                new CodeInstruction(OpCodes.Call, nativeTransformObserved));
            Add(after, positionGetter, new CodeInstruction(OpCodes.Dup),
                new CodeInstruction(OpCodes.Call, positionObserved));
            Add(after, positionStore, new CodeInstruction(OpCodes.Call, positionStored));
            foreach (int retIndex in returns)
                Add(before, retIndex, new CodeInstruction(OpCodes.Ldarg_0),
                    new CodeInstruction(OpCodes.Call, bodyReturned));

            var result = new List<CodeInstruction>(original.Count + 12 + returns.Count * 2);
            for (int i = 0; i < original.Count; i++)
            {
                if (before.TryGetValue(i, out List<CodeInstruction> prefix))
                    result.AddRange(prefix);
                result.Add(new CodeInstruction(original[i]));
                if (after.TryGetValue(i, out List<CodeInstruction> suffix))
                    result.AddRange(suffix);
            }
            rewritten = result;
            worldShapeFailure = null;
            return true;
        }

        private static IEnumerable<CodeInstruction> SceneCallbackTranspiler(
            IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            List<CodeInstruction> original = instructions?.ToList();
            if (original == null)
            {
                sceneShapeEmitted = false;
                return Enumerable.Empty<CodeInstruction>();
            }
            if (!TryRewriteSceneCallback(original, __originalMethod,
                    out List<CodeInstruction> rewritten))
            {
                sceneShapeEmitted = false;
                return original;
            }
            sceneShapeEmitted = true;
            sceneShapeFailure = null;
            return rewritten;
        }

        private static bool TryRewriteSceneCallback(IList<CodeInstruction> original,
            MethodBase originalMethod, out List<CodeInstruction> rewritten)
        {
            rewritten = null;
            sceneShapeFailure = "callback metadata, unique callsite, or stack/EH analysis changed";
            MethodInfo expected = typeof(GameLoader).GetMethod("OnSceneLoaded", Members,
                null, new[] { typeof(Scene), typeof(LoadSceneMode) }, null);
            MethodInfo producer = typeof(World).GetMethod("FindAndRemovePlayerPrefab", Members,
                null, Type.EmptyTypes, null);
            MethodInfo initialMapBinary = typeof(SerializableGameMap).GetMethod("ToBinary", Members,
                null, new[] { typeof(bool) }, null);
            FieldInfo singleton = typeof(MainGame).GetField("me", Members);
            FieldInfo worldField = typeof(MainGame).GetField("world", Members);
            FieldInfo saveField = typeof(MainGame).GetField("save", Members);
            FieldInfo mapField = typeof(GameSave).GetField("map", Members);
            FieldInfo initialMapBinaryField = typeof(GameLoader).GetField("initial_map_bin", Members);
            List<int> calls = FindCalls(original, producer);
            List<int> initialMapBinaryCalls = FindCalls(original, initialMapBinary);
            if (!Equals(originalMethod, expected) || calls.Count != 1 ||
                initialMapBinaryCalls.Count != 1 || initialMapBinary == null ||
                saveField == null || mapField == null || initialMapBinaryField == null ||
                !IsMethod(originalMethod as MethodInfo, typeof(GameLoader), "OnSceneLoaded",
                    typeof(void), true, new[] { typeof(Scene), typeof(LoadSceneMode) }) ||
                !NativeMembersMatch() ||
                !NativeStartupControlFlowFence.TryAnalyzeStack(original,
                    originalMethod, out int[] afterDepth))
                return false;

            int call = calls[0];
            List<int> significant = SignificantIndices(original);
            List<int> returns = Enumerable.Range(0, original.Count)
                .Where(index => original[index].opcode == OpCodes.Ret).ToList();
            int worldLoad = PreviousSignificant(significant, call);
            int mainLoad = worldLoad < 0 ? -1 : PreviousSignificant(significant, worldLoad);
            sceneShapeFailure = "native MainGame.me.world callsite or call stack changed";
            if (worldLoad < 0 || mainLoad < 0 ||
                !Equals(original[worldLoad].operand, worldField) ||
                original[worldLoad].opcode != OpCodes.Ldfld ||
                !Equals(original[mainLoad].operand, singleton) ||
                original[mainLoad].opcode != OpCodes.Ldsfld ||
                afterDepth[call] != 0 || returns.Count == 0 ||
                returns.Any(index => afterDepth[index] != 0 ||
                    original[index].labels.Count != 0 || original[index].blocks.Count != 0) ||
                !AllReturnsOutsideEh(original, returns))
                return false;

            // The producer call's receiver must come from this exact native
            // MainGame.me.world load. Retain the original branch-free fixture
            // form and separately admit only the installed game's exact pair
            // of scene-description null guards, whose branches target the
            // first instruction of each subsequent block.
            bool branchFreeReceiver = true;
            for (int i = mainLoad; i <= call; i++)
                if (original[i].labels.Count != 0 || original[i].blocks.Count != 0)
                {
                    branchFreeReceiver = false;
                    break;
                }
            bool exactInstalledGuardedReceiver = branchFreeReceiver ||
                HasExactInstalledSceneDescriptionGuards(original, significant,
                    mainLoad, worldLoad, call, afterDepth, singleton, worldField,
                    producer);
            sceneShapeFailure = "native MainGame.me.world receiver region gained an alternate entry or EH boundary";
            if (!exactInstalledGuardedReceiver)
                return false;

            int binaryCall = initialMapBinaryCalls[0];
            int atGameStart = PreviousSignificant(significant, binaryCall);
            int mapLoad = atGameStart < 0 ? -1 : PreviousSignificant(significant, atGameStart);
            int saveLoad = mapLoad < 0 ? -1 : PreviousSignificant(significant, mapLoad);
            int binaryMainLoad = saveLoad < 0 ? -1 : PreviousSignificant(significant, saveLoad);
            int binaryStore = NextSignificant(significant, binaryCall);
            sceneShapeFailure = "native cold initial-map ToBinary receiver or literal-true callsite changed";
            if (binaryCall <= call || atGameStart < 0 || mapLoad < 0 || saveLoad < 0 ||
                binaryMainLoad < 0 || binaryStore < 0 ||
                original[binaryMainLoad].opcode != OpCodes.Ldsfld ||
                !Equals(original[binaryMainLoad].operand, singleton) ||
                original[saveLoad].opcode != OpCodes.Ldfld ||
                !Equals(original[saveLoad].operand, saveField) ||
                original[mapLoad].opcode != OpCodes.Ldfld ||
                !Equals(original[mapLoad].operand, mapField) ||
                !IsLdcI4One(original[atGameStart]) ||
                original[binaryCall].opcode != OpCodes.Callvirt ||
                !Equals(original[binaryCall].operand, initialMapBinary) ||
                original[binaryStore].opcode != OpCodes.Stsfld ||
                !Equals(original[binaryStore].operand, initialMapBinaryField) ||
                initialMapBinaryField.FieldType != typeof(byte[]) ||
                afterDepth[binaryCall] != 1 || afterDepth[binaryStore] != 0)
                return false;
            for (int i = binaryMainLoad; i <= binaryStore; i++)
                if (original[i].labels.Count != 0 || original[i].blocks.Count != 0 ||
                    original[i].opcode == OpCodes.Nop)
                    return false;

            MethodInfo bridge = Hook(nameof(NativeBootstrapOriginCustody.RunWorldProducerFromScene),
                typeof(World), typeof(Scene));
            MethodInfo initialMapBridge = Hook(
                nameof(NativeBootstrapOriginCustody.RunInitialMapToBinaryFromScene),
                typeof(SerializableGameMap), typeof(bool));
            MethodInfo normalReturn = Hook(
                nameof(NativeBootstrapOriginCustody.MarkSceneCallbackNormalReturn), typeof(Scene));
            if (!IsStaticVoid(bridge) || !IsStaticByteArray(initialMapBridge) ||
                !IsStaticVoid(normalReturn))
                return false;

            var normalReturns = new Dictionary<int, List<CodeInstruction>>();
            foreach (int retIndex in returns)
                Add(normalReturns, retIndex,
                    new CodeInstruction(OpCodes.Ldarg_0),
                    new CodeInstruction(OpCodes.Call, normalReturn));
            var result = new List<CodeInstruction>(original.Count + 1 + returns.Count * 2);
            for (int i = 0; i < original.Count; i++)
            {
                if (normalReturns.TryGetValue(i, out List<CodeInstruction> marker))
                    result.AddRange(marker);
                if (i == call) result.Add(new CodeInstruction(OpCodes.Ldarg_0));
                CodeInstruction clone = new CodeInstruction(original[i]);
                if (i == call)
                {
                    clone.opcode = OpCodes.Call;
                    clone.operand = bridge;
                }
                else if (i == binaryCall)
                {
                    clone.opcode = OpCodes.Call;
                    clone.operand = initialMapBridge;
                }
                result.Add(clone);
            }
            rewritten = result;
            sceneShapeFailure = null;
            return true;
        }

        private static bool HasExactInstalledSceneDescriptionGuards(
            IList<CodeInstruction> code, IList<int> significant, int mainLoad,
            int worldLoad, int call, int[] afterDepth, FieldInfo singleton,
            FieldInfo worldField, MethodInfo producer)
        {
            FieldInfo mainDescription = typeof(GameLoader).GetField("_sd_main", Members);
            FieldInfo worldDescription = typeof(GameLoader).GetField("_sd_world", Members);
            MethodInfo objectEquality = typeof(UnityEngine.Object).GetMethod(
                "op_Equality", Members, null,
                new[] { typeof(UnityEngine.Object), typeof(UnityEngine.Object) }, null);
            MethodInfo logError = typeof(Debug).GetMethod("LogError", Members,
                null, new[] { typeof(object) }, null);
            if (mainDescription == null || worldDescription == null ||
                objectEquality == null || logError == null ||
                !IsFieldInstruction(code, mainLoad, OpCodes.Ldsfld, singleton) ||
                !IsFieldInstruction(code, worldLoad, OpCodes.Ldfld, worldField) ||
                code[call].opcode != OpCodes.Callvirt ||
                !Equals(code[call].operand, producer) ||
                worldLoad != mainLoad + 1 || call != worldLoad + 1)
                return false;

            int worldErrorReturn = PreviousSignificant(significant, mainLoad);
            int worldErrorLog = worldErrorReturn < 0 ? -1 :
                PreviousSignificant(significant, worldErrorReturn);
            int worldErrorLiteral = worldErrorLog < 0 ? -1 :
                PreviousSignificant(significant, worldErrorLog);
            int worldGuardBranch = worldErrorLiteral < 0 ? -1 :
                PreviousSignificant(significant, worldErrorLiteral);
            int worldGuardEquality = worldGuardBranch < 0 ? -1 :
                PreviousSignificant(significant, worldGuardBranch);
            int worldGuardNull = worldGuardEquality < 0 ? -1 :
                PreviousSignificant(significant, worldGuardEquality);
            int worldGuardLoad = worldGuardNull < 0 ? -1 :
                PreviousSignificant(significant, worldGuardNull);

            int mainErrorReturn = worldGuardLoad < 0 ? -1 :
                PreviousSignificant(significant, worldGuardLoad);
            int mainErrorLog = mainErrorReturn < 0 ? -1 :
                PreviousSignificant(significant, mainErrorReturn);
            int mainErrorLiteral = mainErrorLog < 0 ? -1 :
                PreviousSignificant(significant, mainErrorLog);
            int mainGuardBranch = mainErrorLiteral < 0 ? -1 :
                PreviousSignificant(significant, mainErrorLiteral);
            int mainGuardEquality = mainGuardBranch < 0 ? -1 :
                PreviousSignificant(significant, mainGuardBranch);
            int mainGuardNull = mainGuardEquality < 0 ? -1 :
                PreviousSignificant(significant, mainGuardEquality);
            int mainGuardLoad = mainGuardNull < 0 ? -1 :
                PreviousSignificant(significant, mainGuardNull);

            if (mainGuardLoad < 0 || worldGuardLoad < 0 ||
                mainGuardLoad + 1 != mainGuardNull ||
                mainGuardNull + 1 != mainGuardEquality ||
                mainGuardEquality + 1 != mainGuardBranch ||
                mainGuardBranch + 1 != mainErrorLiteral ||
                mainErrorLiteral + 1 != mainErrorLog ||
                mainErrorLog + 1 != mainErrorReturn ||
                mainErrorReturn + 1 != worldGuardLoad ||
                worldGuardLoad + 1 != worldGuardNull ||
                worldGuardNull + 1 != worldGuardEquality ||
                worldGuardEquality + 1 != worldGuardBranch ||
                worldGuardBranch + 1 != worldErrorLiteral ||
                worldErrorLiteral + 1 != worldErrorLog ||
                worldErrorLog + 1 != worldErrorReturn ||
                worldErrorReturn + 1 != mainLoad ||
                !IsFieldInstruction(code, mainGuardLoad, OpCodes.Ldsfld,
                    mainDescription) ||
                !IsFieldInstruction(code, worldGuardLoad, OpCodes.Ldsfld,
                    worldDescription) ||
                code[mainGuardNull].opcode != OpCodes.Ldnull ||
                code[worldGuardNull].opcode != OpCodes.Ldnull ||
                code[mainGuardEquality].opcode != OpCodes.Call ||
                !Equals(code[mainGuardEquality].operand, objectEquality) ||
                code[worldGuardEquality].opcode != OpCodes.Call ||
                !Equals(code[worldGuardEquality].operand, objectEquality) ||
                !IsBranchFalse(code[mainGuardBranch].opcode) ||
                !IsBranchFalse(code[worldGuardBranch].opcode) ||
                !Equals(code[mainErrorLiteral].operand,
                    "Scene description for the Main (GUI) scene not found!") ||
                !Equals(code[worldErrorLiteral].operand,
                    "Scene description for the World scene not found!") ||
                code[mainErrorLiteral].opcode != OpCodes.Ldstr ||
                code[worldErrorLiteral].opcode != OpCodes.Ldstr ||
                code[mainErrorLog].opcode != OpCodes.Call ||
                !Equals(code[mainErrorLog].operand, logError) ||
                code[worldErrorLog].opcode != OpCodes.Call ||
                !Equals(code[worldErrorLog].operand, logError) ||
                code[mainErrorReturn].opcode != OpCodes.Ret ||
                code[worldErrorReturn].opcode != OpCodes.Ret ||
                afterDepth[mainGuardBranch] != 0 ||
                afterDepth[worldGuardBranch] != 0 ||
                afterDepth[mainLoad] != 1 || afterDepth[worldLoad] != 1 ||
                afterDepth[call] != 0 ||
                !HasOnlyExactIncomingBranch(code, worldGuardLoad,
                    mainGuardBranch) ||
                !HasOnlyExactIncomingBranch(code, mainLoad,
                    worldGuardBranch))
                return false;

            for (int i = mainGuardLoad; i <= call; i++)
            {
                int expectedLabels = i == worldGuardLoad || i == mainLoad ? 1 : 0;
                if (code[i].labels.Count != expectedLabels ||
                    code[i].blocks.Count != 0 || code[i].opcode == OpCodes.Nop)
                    return false;
            }
            return true;
        }

        private static bool IsFieldInstruction(IList<CodeInstruction> code,
            int index, OpCode opcode, FieldInfo field) =>
            index >= 0 && index < code.Count && code[index].opcode == opcode &&
            Equals(code[index].operand, field);

        private static bool IsBranchFalse(OpCode opcode) =>
            opcode == OpCodes.Brfalse || opcode == OpCodes.Brfalse_S;

        private static bool HasOnlyExactIncomingBranch(
            IList<CodeInstruction> code, int targetIndex, int sourceIndex)
        {
            if (targetIndex < 0 || targetIndex >= code.Count ||
                sourceIndex < 0 || sourceIndex >= code.Count ||
                code[targetIndex].labels.Count != 1 ||
                !IsBranchFalse(code[sourceIndex].opcode) ||
                !(code[sourceIndex].operand is Label sourceTarget) ||
                !sourceTarget.Equals(code[targetIndex].labels[0]))
                return false;

            Label target = code[targetIndex].labels[0];
            int incoming = 0;
            for (int i = 0; i < code.Count; i++)
            {
                if (code[i].operand is Label branchTarget &&
                    branchTarget.Equals(target))
                    incoming++;
                else if (code[i].operand is Label[] switchTargets &&
                    switchTargets.Any(branchTarget => branchTarget.Equals(target)))
                    incoming++;
            }
            return incoming == 1;
        }

        private static void SceneCallbackPrefix(Scene __0, out object __state)
        {
            __state = NativeBootstrapOriginCustody.EnterSceneCallback(__0);
        }

        private static Exception SceneCallbackFinalizer(Exception __exception,
            object __state)
        {
            NativeBootstrapOriginCustody.ExitSceneCallback(__state, __exception);
            return __exception;
        }

        private static void WorldRootPrefix(out object __state)
        {
            __state = NativeBootstrapOriginCustody.BeginWorldRootTransition();
        }

        private static Exception WorldRootFinalizer(Exception __exception,
            object __state)
        {
            NativeBootstrapOriginCustody.EndWorldRootTransition(__state, __exception);
            return __exception;
        }

        private static void GuiScenePrefix(MainGame __instance, out object __state)
        {
            __state = NativeBootstrapOriginCustody.BeginGuiSceneTransition(__instance);
        }

        private static Exception GuiSceneFinalizer(Exception __exception,
            MainGame __instance, object __state)
        {
            NativeBootstrapOriginCustody.EndGuiSceneTransition(__instance, __state, __exception);
            return __exception;
        }

        private static MethodInfo Hook(string name, params Type[] parameters)
        {
            return typeof(NativeBootstrapOriginCustody).GetMethod(name,
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
                null, parameters, null);
        }

        private static bool IsStaticVoid(MethodInfo method)
        {
            return method != null && method.DeclaringType == typeof(NativeBootstrapOriginCustody) &&
                method.IsStatic && method.ReturnType == typeof(void);
        }

        private static bool IsStaticByteArray(MethodInfo method) => method != null &&
            method.DeclaringType == typeof(NativeBootstrapOriginCustody) && method.IsStatic &&
            method.ReturnType == typeof(byte[]);

        private static List<int> SignificantIndices(IList<CodeInstruction> code)
        {
            return Enumerable.Range(0, code.Count)
                .Where(index => code[index].opcode != OpCodes.Nop).ToList();
        }

        private static List<int> FindFields(IList<CodeInstruction> code,
            OpCode opcode, FieldInfo field)
        {
            var result = new List<int>();
            for (int i = 0; i < code.Count; i++)
                if (code[i].opcode == opcode && Equals(code[i].operand, field)) result.Add(i);
            return result;
        }

        private static List<int> FindCalls(IList<CodeInstruction> code, MethodInfo method)
        {
            var result = new List<int>();
            for (int i = 0; i < code.Count; i++)
                if ((code[i].opcode == OpCodes.Call || code[i].opcode == OpCodes.Callvirt) &&
                    Equals(code[i].operand, method)) result.Add(i);
            return result;
        }

        private static int NextSignificant(IList<int> significant, int index)
        {
            int position = significant.IndexOf(index);
            return position >= 0 && position + 1 < significant.Count
                ? significant[position + 1] : -1;
        }

        private static int PreviousSignificant(IList<int> significant, int index)
        {
            int position = significant.IndexOf(index);
            return position > 0 ? significant[position - 1] : -1;
        }

        private static bool IsBranchTrue(OpCode opcode)
        {
            return opcode == OpCodes.Brtrue || opcode == OpCodes.Brtrue_S;
        }

        private static bool IsLdcI4One(CodeInstruction instruction)
        {
            return instruction.opcode == OpCodes.Ldc_I4_1 ||
                (instruction.opcode == OpCodes.Ldc_I4_S &&
                 instruction.operand is sbyte value && value == 1) ||
                (instruction.opcode == OpCodes.Ldc_I4 &&
                 instruction.operand is int integer && integer == 1);
        }

        private static bool IsLocalLoadOfType(CodeInstruction instruction,
            MethodBase method, Type expectedType)
        {
            if (instruction == null || method == null || expectedType == null) return false;
            int index = instruction.opcode == OpCodes.Ldloc_0 ? 0 :
                instruction.opcode == OpCodes.Ldloc_1 ? 1 :
                instruction.opcode == OpCodes.Ldloc_2 ? 2 :
                instruction.opcode == OpCodes.Ldloc_3 ? 3 : -1;
            if (index < 0 && (instruction.opcode == OpCodes.Ldloc ||
                    instruction.opcode == OpCodes.Ldloc_S))
            {
                if (instruction.operand is LocalBuilder local) index = local.LocalIndex;
                else if (instruction.operand is int integer) index = integer;
            }
            LocalVariableInfo[] locals = method.GetMethodBody()?.LocalVariables.ToArray();
            return index >= 0 && locals != null && index < locals.Length &&
                locals[index].LocalType == expectedType;
        }

        private static bool TryFindLabelIndex(IList<CodeInstruction> code,
            Label label, out int index)
        {
            index = -1;
            for (int i = 0; i < code.Count; i++)
                if (code[i].labels.Contains(label))
                {
                    if (index >= 0) return false;
                    index = i;
                }
            return index >= 0;
        }

        private static bool AllReturnsOutsideEh(IList<CodeInstruction> code,
            IEnumerable<int> returns)
        {
            foreach (int index in returns)
            {
                if (code[index].blocks.Any(block =>
                        block.blockType != ExceptionBlockType.EndExceptionBlock))
                    return false;
                if (index > 0 && code[index - 1].blocks.Any(block =>
                        block.blockType == ExceptionBlockType.BeginExceptionBlock ||
                        block.blockType == ExceptionBlockType.BeginCatchBlock ||
                        block.blockType == ExceptionBlockType.BeginFinallyBlock ||
                        block.blockType == ExceptionBlockType.BeginFaultBlock))
                    return false;
            }
            return true;
        }

        private static void Add(Dictionary<int, List<CodeInstruction>> target,
            int index, params CodeInstruction[] instructions)
        {
            if (!target.TryGetValue(index, out List<CodeInstruction> list))
            {
                list = new List<CodeInstruction>();
                target.Add(index, list);
            }
            list.AddRange(instructions);
        }
    }
}
